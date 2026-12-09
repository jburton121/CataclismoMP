using DigitalSun.Castle;
using DigitalSun.Castle.UI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static readonly HashSet<int> publishedRebuildSites = new();
    private static readonly HashSet<int> currentRebuildSites = new();
    private readonly record struct RebuildSite(string Type, Vector3 Position, Rotation Rotation);
    private static readonly Dictionary<int, RebuildSite> guestRebuildSites = new();
    private static StructureRebuildingController rebuildController;
    private static StructureRebuildInputHandler rebuildInput;
    private static StructureRebuildButtonController rebuildButton;
    private static DayNightManager rebuildDayNight;
    private static bool? publishedRebuildReady;
    private static bool guestRebuildReady;
    private static bool rebuildLedgerDirty;

    private static StructureRebuildingController RebuildController =>
        rebuildController != null ? rebuildController : rebuildController = Object.FindFirstObjectByType<StructureRebuildingController>();

    private static void ResetRebuilding()
    {
        publishedRebuildSites.Clear();
        currentRebuildSites.Clear();
        guestRebuildSites.Clear();
        rebuildController = null;
        rebuildInput = null;
        rebuildButton = null;
        rebuildDayNight = null;
        publishedRebuildReady = null;
        guestRebuildReady = rebuildLedgerDirty = false;
    }

    private static bool CaptureRebuild(StructureRebuildInputHandler __instance)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        if (!__instance._isSelecting)
            return false;

        __instance.GetCorrectedBlueprintAreaSelectStartEndPosition(__instance._startSelectionPosition,
            __instance._endSelectionPosition, out var start, out var end);
        __instance.CancelStructureRebuildAreaSelection();
        if (CanOrder && guestRebuildReady)
            SendRequest("rebuild", FormattableString.Invariant($" {start.x:R} {start.y:R} {start.z:R} {end.x:R} {end.y:R} {end.z:R}"));
        return false;
    }

    private static bool ExecuteRebuild(int number, Vector3 start, Vector3 end)
    {
        var controller = RebuildController;
        if (!HostCanRebuild(controller) || controller._isCurrentlyInstancing)
            return false;

        var maxSpan = controller.GetMaxStructureRebuildAreaSize() + 1f;
        if (MathF.Abs(end.x - start.x) > maxSpan || MathF.Abs(end.z - start.z) > maxSpan)
            return false;

        var temporaryPreview = !controller._rebuildingModeEnabled;
        try
        {
            if (temporaryPreview)
                controller.GeneratePreviewStructureRebuild();
            Physics.SyncTransforms();
            var colliders = controller.GetPreviewCollidersInside(start, end);
            if (colliders?.Length is not > 0)
                return false;
            controller.InstantiateSelectedPieces(colliders);
            if (!controller._isCurrentlyInstancing)
                return false;
            log.LogInfo($"Co-op host rebuild {number} selected {colliders.Length} preview colliders in {start} to {end}.");
            return true;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest rebuild {number} could not start: {error.Message}");
            return false;
        }
        finally
        {
            // The first native iterator step copies the records out of the preview colliders before yielding.
            if (temporaryPreview)
                CleanupRebuildPreview(controller);
        }
    }

    private static bool HostCanRebuild(StructureRebuildingController controller)
    {
        if (rebuildDayNight == null)
            rebuildDayNight = Object.FindFirstObjectByType<DayNightManager>();
        return controller != null && controller.isActiveAndEnabled && controller.IsValidLevelForStructureRebuild
            && rebuildDayNight != null && rebuildDayNight.GetCurrentDayNightPhase() == DayNightPhase.Day
            && controller._destroyedDiscreteEntityDataList?.Count is > 0;
    }

    private static void HostRebuildPhaseChanged()
    {
        if (!guest && match != null && connection.HasCompatiblePeer)
            SyncRebuildSites();
    }

    private static void CleanupRebuildPreview(StructureRebuildingController __instance)
    {
        if (match == null || guest || __instance == null || __instance._rebuildingModeEnabled)
            return;
        try
        {
            __instance.DeleteCurrentRebuildPreviewStructure();
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host rebuild preview cleanup failed: {error.Message}");
        }
    }

    private static void SyncRebuildSites()
    {
        var controller = RebuildController;
        var ledger = controller?._destroyedDiscreteEntityDataList;
        currentRebuildSites.Clear();
        if (ledger != null)
        {
            foreach (var site in ledger)
            {
                if (site == null || string.IsNullOrEmpty(site.entityTypeName))
                    continue;
                var id = site.worldEntityUniqueID;
                if (id < 0 || !currentRebuildSites.Add(id) || publishedRebuildSites.Contains(id))
                    continue;
                var p = site.position;
                if (connection.Send(FormattableString.Invariant($"match rebuild-add {match} {id} {(int)site.discreteRotation} {p.x:R} {p.y:R} {p.z:R} {site.entityTypeName}")))
                    publishedRebuildSites.Add(id);
            }
        }
        foreach (var id in publishedRebuildSites.Where(id => !currentRebuildSites.Contains(id)).ToArray())
            if (connection.Send(FormattableString.Invariant($"match rebuild-remove {match} {id}")))
                publishedRebuildSites.Remove(id);
        var ready = currentRebuildSites.Count > 0 && HostCanRebuild(controller);
        if (ready != publishedRebuildReady && publishedRebuildSites.SetEquals(currentRebuildSites)
            && connection.Send($"match rebuild-ready {match} {(ready ? 1 : 0)}"))
        {
            publishedRebuildReady = ready;
            log.LogInfo($"Co-op host rebuild ready={ready} sites={currentRebuildSites.Count}.");
        }
    }

    private static void ReceiveRebuildSite(string[] parts)
    {
        if (parts[1] == "rebuild-ready")
        {
            if (parts.Length == 4 && parts[3] is "0" or "1")
                guestRebuildReady = parts[3] == "1";
            return;
        }
        if (parts.Length < 4 || !Integer(parts[3], out var id) || id < 0)
            return;

        if (parts[1] == "rebuild-remove")
        {
            if (parts.Length == 4 && guestRebuildSites.Remove(id))
                rebuildLedgerDirty = true;
            return;
        }

        if (parts.Length != 9 || guestRebuildSites.ContainsKey(id)
            || !Integer(parts[4], out var rotation) || !Enum.IsDefined(typeof(Rotation), rotation)
            || !TryPosition(parts, out var position))
            return;
        guestRebuildSites.Add(id, new RebuildSite(parts[8], position, (Rotation)rotation));
        rebuildLedgerDirty = true;
    }

    internal static void PresentGuestRebuild()
    {
        if (!guest || match == null || RebuildController is not { } controller
            || controller == null || controller._destroyedDiscreteEntityDataList is not { } ledger
            || controller._serializationManager is not { } serialization)
            return;
        if (rebuildButton == null)
            rebuildButton = Object.FindFirstObjectByType<StructureRebuildButtonController>(FindObjectsInactive.Include);
        var button = rebuildButton?.button;
        var ready = guestRebuildReady && CanOrder && guestRebuildSites.Count > 0 && ledger.Count > 0;
        if (button != null && button.interactable != ready)
        {
            button.interactable = ready;
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest rebuild ready={ready} sites={guestRebuildSites.Count}.");
        }
        if (!rebuildLedgerDirty && ledger.Count == guestRebuildSites.Count)
            return;
        if (rebuildInput == null)
            rebuildInput = Object.FindFirstObjectByType<StructureRebuildInputHandler>();
        if (rebuildInput != null && rebuildInput._isSelecting)
            return;
        try
        {
            var faction = GameHooks.World?.GetPlayerCoreEntity()?._factionName;
            if (string.IsNullOrEmpty(faction))
                return;
            ledger.Clear();
            foreach (var (id, site) in guestRebuildSites.ToArray())
            {
                var type = serialization.GetEntityTypeByName(site.Type)?.TryCast<DiscreteEntityType>();
                if (type == null)
                {
                    guestRebuildSites.Remove(id);
                    continue;
                }
                ledger.Add(new SerializableDiscreteEntityData
                {
                    worldEntityUniqueID = id, entityTypeName = type.name, factionName = faction,
                    position = site.Position, discreteRotation = site.Rotation,
                    entityComponentsDataCollection = new Il2CppSystem.Collections.Generic.Dictionary<string, SerializableEntityComponentData>()
                });
            }
            rebuildLedgerDirty = false;
            if (controller._rebuildingModeEnabled)
                controller.GeneratePreviewStructureRebuild();
            if (button != null)
                button.interactable = guestRebuildReady && CanOrder && ledger.Count > 0;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest rebuild preview refresh failed: {error.Message}");
        }
    }
}
