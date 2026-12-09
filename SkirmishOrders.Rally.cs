using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static readonly Dictionary<IntPtr, (int Id, Vector3 Point)> rallyInput = new();
    private static int rallyInputDepth;

    private static void ResetRallyInput()
    {
        rallyInput.Clear();
        rallyInputDepth = 0;
    }

    private static void BeginRallyInput(out bool __state)
    {
        __state = SkirmishSync.IsGuestPlaying;
        if (__state)
            rallyInputDepth++;
    }

    private static Exception EndRallyInput(bool __state, Exception __exception)
    {
        if (!__state || --rallyInputDepth != 0)
            return __exception;
        try
        {
            if (__exception == null && CanOrder)
                foreach (var (id, point) in rallyInput.Values)
                    SendRally(id, point, "keep");
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest rally capture failed: {error.Message}");
        }
        finally
        {
            rallyInput.Clear();
        }
        return __exception;
    }

    private static bool CaptureRallyDestination(ProductionComponent __instance, Vector3 __0)
    {
        if (rallyInputDepth == 0)
            return true;
        if (CanOrder && SkirmishWorld.TryGetPlayerStructureId(__instance.GetWorldEntity()?.TryCast<DiscreteEntity>(), out var id))
            rallyInput[__instance.Pointer] = (id, __0);
        return false;
    }

    private static bool CaptureRallyInteractor(ProductionComponent __instance, Collider __0)
    {
        if (rallyInputDepth == 0)
            return true;
        if (!rallyInput.Remove(__instance.Pointer, out var pending) || !CanOrder)
            return false;
        if (__0 == null)
        {
            SendRally(pending.Id, pending.Point, "keep");
            return false;
        }
        var target = __0.GetComponentInParent<CollisionWorldEntityOwner>()?.GetWorldEntity();
        if (target == null || target.GetInteractablesHandler() == null)
            SendRally(pending.Id, pending.Point, "clear");
        else if (SkirmishWorld.TryGetReplicaId(target, out var targetId))
            SendRally(pending.Id, pending.Point, FormattableString.Invariant($"entity {targetId}"));
        else if (target.TryCast<DiscreteEntity>() != null && target.GetEntityType()?.name is { Length: > 0 } name)
        {
            var p = target.transform.position;
            SendRally(pending.Id, pending.Point, FormattableString.Invariant($"static {Uri.EscapeDataString(name)} {p.x:R} {p.y:R} {p.z:R}"));
        }
        else
            connection.SetStatus("That rally target is unavailable.");
        return false;
    }

    private static bool CaptureRallyReset(ProductionComponent __instance)
    {
        if (!SkirmishSync.IsGuestPlaying
            || !SkirmishWorld.TryGetPlayerStructureId(__instance.GetWorldEntity()?.TryCast<DiscreteEntity>(), out var id))
            return true;
        rallyInput.Remove(__instance.Pointer);
        if (CanOrder)
            SendRequest("rally", FormattableString.Invariant($" {id} reset"));
        return false;
    }

    private static void SendRally(int id, Vector3 point, string target) =>
        SendRequest("rally", FormattableString.Invariant($" {id} {point.x:R} {point.y:R} {point.z:R} {target}"));

    private static void ReceiveRallyOrder(string[] parts)
    {
        if (parts.Length < 6 || !Integer(parts[4], out var id) || id < 0)
            return;
        var reset = parts.Length == 6 && parts[5] == "reset";
        Vector3 point = default, staticPosition = default;
        var target = -1;
        if (!reset && (parts.Length < 9 || !TryPosition(parts, out point) || !(parts[8] switch
        {
            "keep" or "clear" => parts.Length == 9,
            "entity" => parts.Length == 10 && Integer(parts[9], out target) && target >= 0,
            "static" => parts.Length == 13 && parts[9].Length <= 180 && TryPosition(parts, out staticPosition, 10),
            _ => false
        })))
            return;
        if (!AcceptRequest(parts[3], out var number))
            return;
        var accepted = false;
        try
        {
            if (FindUsableProducer(id) is { } producer && producer.HasFlag())
            {
                if (reset)
                {
                    producer.ResetSpawnDestination();
                    accepted = true;
                }
                else if (GameHooks.Level is { } level && level != null && level.IsPositionInPlayableArea(point)
                    && producer.navigationPreset is { } navigation && navigation != null
                    && ExperimentalPathfindingUtils.SamplePositionMap(point, new Vector3(0.9f, 0.9f, 0.9f),
                        navigation.agentTypeID, navigation.areaMask, out _))
                {
                    var handler = parts[8] switch
                    {
                        "keep" => producer._spawnInteractables,
                        "entity" => SkirmishWorld.FindHostRallyTarget(target)?.GetInteractablesHandler(),
                        "static" => FindStaticRallyTarget(Uri.UnescapeDataString(parts[9]), staticPosition)?.GetInteractablesHandler(),
                        _ => null
                    };
                    if (parts[8] is "keep" or "clear" || handler != null)
                    {
                        producer.SetSpawnDestination(point);
                        producer._spawnInteractables = handler;
                        accepted = true;
                    }
                }
                if (accepted)
                    log.LogInfo($"Co-op host rally {number} producer={id} reset={reset} flag={producer.flagVisuals?.Position} target={producer._spawnInteractables?.GetWorldEntity()?.GetUniqueID()}.");
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest rally {number} at producer {id} failed: {error.Message}");
        }
        Record(number, accepted);
    }

    internal static WorldEntity FindStaticRallyTarget(string type, Vector3 position)
    {
        var world = GameHooks.World;
        if (world == null)
            return null;
        WorldEntity result = null;
        foreach (var candidate in world.GetAllAliveWorldEntities())
        {
            if (candidate == null || candidate.TryCast<DiscreteEntity>() == null || candidate.GetEntityType()?.name != type
                || (candidate.transform.position - position).sqrMagnitude >= 0.01f || candidate.GetInteractablesHandler() == null)
                continue;
            if (result != null)
                return null;
            result = candidate;
        }
        return result;
    }

    private static ProductionComponent FindUsableProducer(int id)
    {
        var producer = SkirmishWorld.FindHostPlayerStructure(id)?.SafeGetAutonomousComponent<ProductionComponent>();
        return producer != null && producer.IsComponentInitialized() && producer.IsComponentActive() && producer.IsFunctional()
            ? producer : null;
    }
}
