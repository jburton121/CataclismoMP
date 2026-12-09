using System.Globalization;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using DigitalSun.Castle;
using DigitalSun.Castle.EnemyManagement;
using DigitalSun.Castle.FSMBehaviours;
using DigitalSun.Castle.UI;
using HarmonyLib;
using Unity.Jobs;
using UnityEngine;
using Selectable = DigitalSun.Castle.ISelectable;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;

namespace CataclismoMP;

public sealed class OrderPump : MonoBehaviour
{
    public OrderPump(IntPtr pointer) : base(pointer) { }

    private void Update() => GameHooks.PollOrders();
}

internal static class GameHooks
{
    private static ManualLogSource log;
    private static LevelManager level;
    private static WorldEntityManager world;
    private static RTSManager rts;
    private static EconomyManager economy;
    private static ConstructionManager construction;
    private static ConstructionInputHandler constructionInput;
    private static bool traceGameplay;
    private static string movePath = "";
    private static string buildPath = "";
    private static long nextPoll;
    private static long lastRequest;
    private static long lastBuildRequest;
    private static int initialEntityTraceCount;
    private static DateTime levelReadyAt;
    private static bool waveTraceActive;
    private static float nextWaveSample;
    private static GenericEnemyMasterMind waveController;
    private static WaveCounts waveCounts;

    internal const string StoneBrickType = "EntityType_Building_Human_Brick_Stone_1x1x1";
    internal static WorldEntityManager World => world;
    internal static LevelManager Level => level;
    internal static EconomyManager Economy => economy;
    internal static bool TraceGameplay => traceGameplay;
    internal static bool BuildInProgress => constructionInput != null
        && (constructionInput.IsPlacingPiece() || constructionInput.IsBrushingPiece());

    private struct WaveCounts
    {
        internal int Started, Finished, NonPlayerUnitsRegistered, PlayerRemoved, NonPlayerUnitsRemoved;
        internal int PositiveDamageReturns, TargetingCalls, NativeStoreSpendCalls, HostResourceUpdates;
    }

    internal static void Install(Harmony harmony, ManualLogSource logger, bool trace, bool localOrders, bool coop)
    {
        log = logger;
        traceGameplay = trace;
        movePath = Path.Combine(Paths.ConfigPath, "CataclismoMP.move");
        buildPath = Path.Combine(Paths.ConfigPath, "CataclismoMP.build");
        Patch(typeof(LevelManager), "SetLevelReadyToBePlayed", typeof(void), after: nameof(LevelReady));
        Patch(typeof(LevelManager), "OnDestroy", typeof(void), before: nameof(LevelClosing));
        Patch(typeof(WorldEntityManager), "AddWorldEntity", typeof(void), after: nameof(EntityAdded), args: [typeof(WorldEntity)]);
        Patch(typeof(RTSManager), "Initialize", typeof(void), after: nameof(RtsReady), args: [typeof(SerializableRTSData)]);
        Patch(typeof(PlayerEntityInputHandler), "ActivateSystemInput", typeof(void), after: nameof(RtsInputReady));

        if (trace || localOrders || coop)
        {
            Patch(typeof(ConstructionInputHandler), "ActivateSystemInput", typeof(void), after: nameof(ConstructionInput));
            Patch(typeof(ConstructionManager), "PlanSelectedPiece", typeof(bool), before: nameof(BuildBeginning), after: nameof(BuildFinished),
                args: [typeof(Vector3), typeof(Rotation), typeof(bool), typeof(bool), typeof(bool), typeof(int)]);
        }

        if (trace || coop)
        {
            Patch(typeof(EconomyManager), "Initialize", typeof(void), after: nameof(EconomyReady), args: [typeof(SerializableEconomyData)]);
            Patch(typeof(WorldEntityManager), "RemoveWorldEntity", typeof(void), before: nameof(EntityRemoved), args: [typeof(WorldEntity)]);
        }
        if (trace)
        {
            Patch(typeof(TimeManager), "ResumeTime", typeof(void), after: nameof(TimeResumed),
                args: [typeof(bool), typeof(bool), typeof(bool), typeof(bool)]);
            Patch(typeof(RTSManager), "MoveTo", typeof(void), before: nameof(MoveDispatched),
                args: [typeof(SelectableList), typeof(Vector3), typeof(bool)]);
            if (coop)
            {
                Patch(typeof(GenericEnemyMasterMind), "CommenceNextWaveGroup", typeof(void), before: nameof(WaveStarted));
                Patch(typeof(GenericEnemyMasterMind), "NotifyEnemyWaveFinished", typeof(void), before: nameof(WaveFinished),
                    args: [typeof(bool)]);
                Patch(typeof(EnemyTargetingController), "ScheduleJobs", typeof(JobHandle), before: nameof(TargetingScheduled),
                    args: [typeof(JobHandle)]);
                Patch(typeof(WorldEntity), nameof(WorldEntity.Damage), typeof(float), after: nameof(DamageApplied),
                    args: [typeof(AttackInfo)]);
                Patch(typeof(EconomyManager), "Spend", typeof(float), after: nameof(ResourceTransaction),
                    args: [typeof(ResourceType), typeof(float)]);
                Patch(typeof(EconomyManager), "Store", typeof(float), after: nameof(ResourceTransaction),
                    args: [typeof(ResourceType), typeof(float), typeof(EconomySource), typeof(bool)]);
            }
        }

        Patch(typeof(PlayerEntityInputHandler), "RtsInteraction", typeof(void), before: nameof(RtsInteraction),
            args: [typeof(Vector2), typeof(bool), typeof(bool)]);

        void Patch(Type owner, string name, Type result, string before = null, string after = null, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(owner, name, args);
            if (method == null || method.IsStatic || method.ReturnType != result)
                throw new MissingMethodException($"Unexpected wrapper signature for {owner.FullName}.{name}");
            harmony.Patch(method, prefix: Callback(before), postfix: Callback(after));
        }

        static HarmonyMethod Callback(string name) => name == null ? null :
            new HarmonyMethod(typeof(GameHooks).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));
    }

    private static void LevelReady(LevelManager __instance)
    {
        level = __instance;
        levelReadyAt = DateTime.UtcNow;
        construction ??= level._timeManager?._constructionManager;
        constructionInput ??= construction?.constructionInputHandler;
        if (traceGameplay)
            log.LogInfo($"trace level-ready worldReady={world != null} rtsReady={rts != null}");
    }

    internal static void BindCoopLevel(LevelManager matchLevel)
    {
        LevelReady(matchLevel);
        world ??= UnityEngine.Object.FindFirstObjectByType<WorldEntityManager>();
        rts ??= UnityEngine.Object.FindFirstObjectByType<RTSManager>();
        economy ??= UnityEngine.Object.FindFirstObjectByType<EconomyManager>();
        if (traceGameplay)
        {
            waveController = UnityEngine.Object.FindFirstObjectByType<GenericEnemyMasterMind>();
            waveCounts = default;
            nextWaveSample = 0;
            waveTraceActive = true;
        }
    }

    internal static void TraceWave(TimeManager clock, bool guest)
    {
        if (!waveTraceActive || Time.realtimeSinceStartup < nextWaveSample)
            return;
        nextWaveSample = Time.realtimeSinceStartup + 5f;
        try
        {
            var inWave = waveController == null ? "unknown" : waveController.WaveInProgress.ToString();
            var role = guest ? "guest" : "host";
            log.LogInfo($"wave-trace {role} ticks={clock.GetScaledGameTimeTicks()} scale={Time.timeScale} active={inWave} "
                + $"started={waveCounts.Started} finished={waveCounts.Finished} nonPlayerUnitsRegistered={waveCounts.NonPlayerUnitsRegistered} "
                + $"playerEntitiesRemoved={waveCounts.PlayerRemoved} nonPlayerUnitsRemoved={waveCounts.NonPlayerUnitsRemoved} damage={waveCounts.PositiveDamageReturns} "
                + $"targetingCalls={waveCounts.TargetingCalls} nativeStoreSpendCalls={waveCounts.NativeStoreSpendCalls} hostResourceUpdates={waveCounts.HostResourceUpdates} "
                + $"stateSequence={SkirmishWorld.StateSequence} pendingRemovals={SkirmishWorld.PendingRemovals} "
                + $"resources={Resources()}");
        }
        catch (Exception error)
        {
            waveTraceActive = false;
            log.LogWarning($"Wave trace disabled: {error.Message}");
        }
    }

    internal static void HostResourceUpdated()
    {
        if (waveTraceActive)
            ++waveCounts.HostResourceUpdates;
    }

    private static void WaveStarted()
    {
        if (waveTraceActive)
            ++waveCounts.Started;
    }

    private static void WaveFinished()
    {
        if (waveTraceActive)
            ++waveCounts.Finished;
    }

    private static void TargetingScheduled()
    {
        if (waveTraceActive)
            ++waveCounts.TargetingCalls;
    }

    private static void DamageApplied(float __result)
    {
        if (waveTraceActive && __result > 0f)
            ++waveCounts.PositiveDamageReturns;
    }

    private static void ResourceTransaction(bool __runOriginal)
    {
        if (waveTraceActive && __runOriginal)
            ++waveCounts.NativeStoreSpendCalls;
    }

    private static void LevelClosing(LevelManager __instance)
    {
        if (level == null || level.Pointer != __instance.Pointer)
            return;
        level = null;
        world = null;
        rts = null;
        economy = null;
        construction = null;
        constructionInput = null;
        waveTraceActive = false;
        waveController = null;
        initialEntityTraceCount = 0;
        if (traceGameplay)
            log.LogInfo("trace level-closing");
    }

    private static void RtsReady(RTSManager __instance) => rts = __instance;
    private static void RtsInputReady(PlayerEntityInputHandler __instance)
    {
        rts = __instance._rtsManager;
        world = __instance._worldEntityManager;
    }
    private static void EconomyReady(EconomyManager __instance) => economy = __instance;
    private static void TimeResumed(bool __0, bool __1) => log.LogInfo($"trace time-resumed playerInput={__0} ingame={__1}");

    private static void EntityAdded(WorldEntityManager __instance, WorldEntity __0)
    {
        world = __instance;
        SkirmishWorld.Add(__0);
        if (waveTraceActive && __0?.TryCast<UnitEntity>() != null && !__0.IsPlayerEntity())
            ++waveCounts.NonPlayerUnitsRegistered;
        if (traceGameplay)
            TraceEntity("registered", __0);
    }

    private static bool EntityRemoved(WorldEntity __0)
    {
        if (!SkirmishWorld.AllowReplicaMutation(__0, SkirmishWorld.ReplicaMutation.Removal))
            return false;
        SkirmishWorld.Remove(__0);
        if (waveTraceActive && __0 != null)
        {
            if (__0.IsPlayerEntity())
                ++waveCounts.PlayerRemoved;
            else if (__0.TryCast<UnitEntity>() != null)
                ++waveCounts.NonPlayerUnitsRemoved;
        }
        if (traceGameplay)
            TraceEntity("removed", __0);
        return true;
    }

    private static void ConstructionInput(ConstructionInputHandler __instance)
    {
        constructionInput = __instance;
        construction = __instance._constructionManager;
    }

    private static void TraceEntity(string action, WorldEntity entity)
    {
        try
        {
            if (entity == null || !entity.IsPlayerEntity())
                return;
            if (level == null && initialEntityTraceCount++ >= 60)
                return;
            log.LogInfo($"trace entity-{action} id={entity.GetUniqueID()} type={entity.GetEntityType()?.name} position={Coordinates(entity.transform.position)}");
        }
        catch (Exception error)
        {
            log.LogDebug($"Entity trace unavailable: {error.Message}");
        }
    }

    private static void BuildBeginning(ConstructionManager __instance, out string __state)
    {
        __state = "unavailable";
        construction = __instance;
        constructionInput ??= __instance.constructionInputHandler;
        if (!traceGameplay)
            return;
        try
        {
            var preview = __instance.GetSelectedDiscreteEntity();
            __state = $"type={preview?.GetEntityType().ToString() ?? "none"} resourcesBefore={Resources()}";
        }
        catch (Exception error)
        {
            log.LogDebug($"Build preview trace unavailable: {error.Message}");
        }
    }

    private static void BuildFinished(Vector3 __0, Rotation __1, bool __result, string __state)
    {
        if (traceGameplay)
            log.LogInfo($"trace build {__state} position={Coordinates(__0)} rotation={__1} accepted={__result} resourcesAfter={Resources()}");
    }

    private static string Resources()
    {
        try
        {
            if (economy == null)
                return "unavailable";
            var totals = new List<string>();
            foreach (var resource in economy.GetAllAvailableConsumableResourceTypes())
                totals.Add(FormattableString.Invariant($"{resource.name}:{economy.GetResourceAvailableAmount(resource):0.##}"));
            return string.Join(",", totals);
        }
        catch (Exception error)
        {
            log.LogDebug($"Economy trace unavailable: {error.Message}");
            return "unavailable";
        }
    }

    private static void MoveDispatched(SelectableList __0, Vector3 __1)
    {
        try
        {
            if (__0 == null)
                return;
            var ids = new List<int>();
            foreach (var selectable in __0)
            {
                var entity = selectable.TryCast<WorldEntity>();
                if (entity != null)
                    ids.Add(entity.GetUniqueID());
            }
            log.LogInfo($"trace move ids={string.Join(",", ids)} destination={Coordinates(__1)}");
        }
        catch (Exception error)
        {
            log.LogDebug($"Move trace unavailable: {error.Message}");
        }
    }

    private static void RtsInteraction(PlayerEntityInputHandler __instance)
    {
        try
        {
            RtsInputReady(__instance);
            if (!traceGameplay)
                return;
            var selected = __instance._selectionManager?.GetSelectedEntities();
            if (selected == null)
                return;
            var ids = new List<int>();
            foreach (var item in selected)
            {
                var entity = item.TryCast<WorldEntity>();
                if (entity != null)
                    ids.Add(entity.GetUniqueID());
            }
            log.LogInfo($"trace ordinary-interaction ids={string.Join(",", ids)}");
        }
        catch (Exception error)
        {
            log.LogDebug($"Interaction trace unavailable: {error.Message}");
        }
    }

    internal static void PollOrders()
    {
        if (level == null || Environment.TickCount64 < nextPoll)
            return;
        nextPoll = Environment.TickCount64 + 250;
        if (world != null && rts != null)
            PollMove();
        if (construction != null && constructionInput != null)
            PollBuild();
    }

    private static void PollMove()
    {
        try
        {
            var parts = ReadOrder(movePath);
            if (parts is not { Length: 5 }
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var request)
                || request <= lastRequest
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var entityId)
                || !Coordinate(parts[2], out var x) || !Coordinate(parts[3], out var y) || !Coordinate(parts[4], out var z))
                return;

            lastRequest = request;
            var destination = new Vector3(x, y, z);
            if (!TryMove(entityId, destination, out var entity))
            {
                log.LogWarning($"move-{request} rejected: check player unit {entityId} and playable destination");
                return;
            }
            log.LogInfo($"move-{request} dispatched id={entityId} type={entity.GetEntityType()?.name} destination={Coordinates(destination)}");
        }
        catch (IOException)
        {
            // The local writer can briefly hold the file while replacing an order.
        }
        catch (Exception error)
        {
            log.LogError($"Local move failed: {error}");
        }
    }

    private static void PollBuild()
    {
        try
        {
            var parts = ReadOrder(buildPath);
            if (parts is not { Length: 5 }
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var request)
                || request <= lastBuildRequest
                || !Coordinate(parts[1], out var x) || !Coordinate(parts[2], out var y) || !Coordinate(parts[3], out var z)
                || !Enum.TryParse<Rotation>(parts[4], true, out var rotation) || !Enum.IsDefined(typeof(Rotation), rotation))
                return;

            if (BuildInProgress)
                return;

            lastBuildRequest = request;
            var position = new Vector3(x, y, z);
            var result = BuildStoneBrick(position, rotation);
            log.LogInfo($"build-{request} {result} position={Coordinates(position)} rotation={rotation}");
        }
        catch (IOException)
        {
            // The local writer can briefly hold the file while replacing an order.
        }
        catch (Exception error)
        {
            log.LogError($"Local build failed: {error}");
        }
    }

    internal static bool TryMove(int entityId, Vector3 destination, out WorldEntity entity)
    {
        entity = null;
        if (level == null || rts == null || world == null || !level.IsPositionInPlayableArea(destination)
            || !world.TryGetWorldEntityByUniqueId(entityId, out entity)
            || entity == null || !entity.IsPlayerEntity() || !entity.IsAlive() || entity.TryCast<UnitEntity>() == null)
            return false;
        var units = new SelectableList();
        units.Add(entity.Cast<Selectable>());
        rts.MoveTo(units, destination, false);
        return true;
    }

    internal static bool TryGroupWorldMove(WorldEntity[] entities, Vector3 destination, bool force)
    {
        if (level == null || rts == null || !level.IsPositionInPlayableArea(destination))
            return false;
        var selectables = new SelectableList();
        foreach (var entity in entities)
            selectables.Add(entity.Cast<Selectable>());
        rts.MoveTo(selectables, destination, force);
        return true;
    }

    internal static bool TryGridMove(int order, WorldEntity unit, Vector3Int tile, bool aggressive, bool? cancelAggressive = null)
    {
        if (level == null || !level.IsTileInPlayableArea(tile.x, tile.z)
            || level._voxelWorldManager == null || level._voxelWorldManager.OutOfBounds(tile)
            || unit.GetEntityMind()?.TryCast<HumanUnitFSMMind>() == null
            || unit.SafeGetAutonomousComponent<PlayerDeployerComponent>() is not { } deployer || deployer == null
            || !deployer.IsComponentInitialized() || !deployer.IsComponentActive()
            || deployer.plannedPlayerDeployerBase is not { } preview || preview == null
            || unit.TryCast<UnitEntity>()?.GetNavAgent()?.TryCast<CastleAgentNavMeshBased>() is not { } agent || agent == null)
            return RejectGridMove(order, unit, tile, "bounds or unit");
        if (cancelAggressive.HasValue && deployer.IsPlanningDeployment())
            return RejectGridMove(order, unit, tile, "host preview active");

        bool valid;
        // The stock predicate writes this flag even with its shader refresh disabled.
        var previewValidity = preview._isValidPosition;
        try
        {
            valid = deployer.CanBeDeployedAt(tile, false);
        }
        finally
        {
            preview._isValidPosition = previewValidity;
        }
        if (!valid)
            return RejectGridMove(order, unit, tile, "placement");

        // GetCenteredDeployPosition uses these offsets for the stock deployment footprint.
        var offset = (deployer.GetDeploySideSize() & 1) != 0 ? 0.5f : 1f;
        var center = new Vector3(tile.x + offset, tile.y, tile.z + offset);
        if (!agent.CalculatePath(center, Time.time, out var route) || route?.TryCast<CastleAgentPath>() is not { } path
            || path == null || path.status != CastlePathStatus.PathComplete)
            return RejectGridMove(order, unit, tile, "incomplete path");
        var end = path.GetPathDestination();
        if (!(Mathf.Abs(end.x - center.x) < 0.5f && Mathf.Abs(end.y - center.y) < 0.5f && Mathf.Abs(end.z - center.z) < 0.5f))
            return RejectGridMove(order, unit, tile, $"path ends at {Coordinates(end)}");

        // ReceiveDeployCommand copies the planned base transform into the reservation.
        deployer.MovePreviewAreaTo(tile, true);
        deployer.StopDeployPreview();
        deployer.ReceiveDeployCommand(tile, aggressive, cancelAggressive ?? !aggressive);
        SkirmishWorld.TrackGridMove(unit, order, tile, center);
        log.LogInfo($"Co-op host grid move {order} unit={unit.GetUniqueID()} tile={tile} pathEnd={Coordinates(end)} reserved={Coordinates(deployer.GetSelectedCenteredDeployPosition())} aggressive={aggressive}.");
        return true;
    }

    private static bool RejectGridMove(int order, WorldEntity unit, Vector3Int tile, string reason)
    {
        log.LogInfo($"Co-op host rejected grid move {order} unit={unit.GetUniqueID()} tile={tile} reason={reason}.");
        return false;
    }

    internal static bool TryStop(WorldEntity unit)
    {
        if (rts == null)
            return false;
        var units = new Il2CppSystem.Collections.Generic.List<WorldEntity>();
        units.Add(unit);
        rts.StopCommandWorldEntities(units);
        return true;
    }

    internal static bool TryAttack(WorldEntity unit, WorldEntity horror, CommandType command, bool capability)
    {
        if (rts == null || !rts.AreFactionRivals(unit, horror) || horror.GetInteractablesHandler() is not { } target || target == null)
            return false;
        var units = new SelectableList();
        units.Add(unit.Cast<Selectable>());
        return rts.TryToInteractWith(units, target, capability, command, horror.transform.position);
    }

    internal static string BuildStoneBrick(Vector3 position, Rotation rotation) =>
        BuildPiece(StoneBrickType, position, rotation);

    internal static bool IsImprovedPiece(WorldEntity entity) =>
        entity.SafeGetAutonomousComponent<ImproveEntityComponent>()?.IsImproved() == true;

    internal static bool ApplyPieceImprovement(WorldEntity entity)
    {
        var improvement = entity.SafeGetAutonomousComponent<ImproveEntityComponent>();
        if (improvement == null || improvement.improvableComponent == null)
            return false;
        if (!improvement.IsImproved())
            improvement.CompleteImprovement(silent: true);
        return improvement.IsImproved();
    }

    internal static string BuildPiece(string typeName, Vector3 position, Rotation rotation, Faction faction = null, bool improved = false)
    {
        var manager = construction;
        if (manager == null || level == null)
            return "rejected: construction is still loading";
        var originalPiece = manager.GetSelectedDiscreteEntity();
        // Local diagnostics borrow the faction from the preview. Co-op passes the faction from the Citadel.
        if (faction == null && (originalPiece == null || manager._selectedFaction == null
            || manager.SelectedPieceData.IsImproved || manager.SelectedPieceData.IsReinforcement))
            return "rejected: select an ordinary host build preview first";
        if (position.x != MathF.Truncate(position.x) || position.y != MathF.Truncate(position.y)
            || position.z != MathF.Truncate(position.z) || !level.IsPositionInPlayableArea(position))
            return "rejected: target must be a snapped position inside the map";

        var type = level._serializationManager.GetEntityTypeByName(typeName);
        if (type == null)
            return "rejected: construction type unavailable";
        if (faction != null)
        {
            var availability = constructionInput?._improvementAvailabilityManager;
            if (type.TryCast<DiscreteEntityType>() == null || level.IsPieceForbidden(type, improved)
                || availability == null || !availability.IsAvailable(type, out _))
                return "rejected: type unavailable for construction";
            if (!UnityEngine.Object.FindObjectsByType<PieceSelectionSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Any(slot => slot.entityType == type && !slot.isHistorySlot && slot._IsImprovedPiece == improved
                    && !slot.IsInventoryPiece() && slot.CanBeShown()
                    && (!improved || (slot.ImproveRecipe != null && slot.IsAvailable()))))
                return "rejected: construction variant unavailable in the build catalog";
        }

        var originalBuildable = manager._selectedBuildableComponent;
        var originalObject = manager._selectedObject;
        var originalType = manager._selectedEntityType;
        var originalFaction = manager._selectedFaction;
        var originalData = manager.SelectedPieceData;
        DiscreteEntity scratch = null;
        try
        {
            if (!manager.TryCreateDiscreteEntity(type, position, Quaternion.identity, faction ?? originalFaction, out scratch) || scratch == null)
                return "rejected: failed to create an isolated construction preview";
            var buildable = scratch.SafeGetAutonomousComponent<AutomaticBuildableComponent>();
            if (buildable == null)
                return "rejected: preview is missing construction state";

            var pivot = scratch.MyPivot;
            if (pivot == null)
                return "rejected: preview has no pivot";
            scratch.SetDiscreteRotation((int)rotation, pivot.transform);
            buildable.InitialiseAsPreview(false);
            manager._selectedDiscretePiece = scratch;
            manager._selectedBuildableComponent = buildable;
            manager._selectedObject = scratch.gameObject;
            manager._selectedEntityType = type;
            manager._selectedFaction = faction ?? originalFaction;
            if (faction != null)
                manager._SelectedPieceData_k__BackingField = EntityAffordabilityData.From(false, improved);
            // The planner reads the preview component for affordability and the selected flags for the actual build.
            if (improved && !ApplyPieceImprovement(scratch))
                return "rejected: improved construction preview unavailable";
            return manager.PlanSelectedPiece(position, rotation, false, false, false, 0) ? "placed" : "rejected by Cataclismo";
        }
        finally
        {
            manager._selectedDiscretePiece = originalPiece;
            manager._selectedBuildableComponent = originalBuildable;
            manager._selectedObject = originalObject;
            manager._selectedEntityType = originalType;
            manager._selectedFaction = originalFaction;
            manager._SelectedPieceData_k__BackingField = originalData;
            if (scratch != null)
                UnityEngine.Object.Destroy(scratch.gameObject);
        }
    }

    private static string[] ReadOrder(string path)
    {
        // A request left on disk must not affect a newly loaded match.
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < levelReadyAt)
            return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (file.Length > 256)
            return null;
        using var reader = new StreamReader(file);
        return reader.ReadLine()?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool Coordinate(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static string Coordinates(Vector3 value) => FormattableString.Invariant($"({value.x:0.###},{value.y:0.###},{value.z:0.###})");
}
