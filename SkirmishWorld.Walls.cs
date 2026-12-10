using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct WallState(byte Raw, short Tier, short Step, float Max, float Health, bool Repairing);

    private static PieceRobustness FindRobustness(WorldEntity entity, bool unit) =>
        !unit && entity.TryCast<DiscreteEntity>() is { } piece && piece.TryGetPieceRobustness(out var robustness)
            ? robustness : null;

    private static void SendWallState(int id, HostEntity item, long stamp, float health, bool repairing)
    {
        var piece = item.Robustness;
        var state = new WallState(piece._pieceRobustness, piece._currentTier, piece.GetCurrentBuiltRobustnessStep(),
            item.Entity.GetCurrentMaxHealth(), health, repairing);
        if (state == item.PublishedWall || !float.IsFinite(state.Max) || state.Max < 0)
            return;
        if (connection.Send(FormattableString.Invariant(
            $"match wall {match} {id} {stamp} {state.Raw} {state.Tier} {state.Step} {state.Max:R} {health:R} {(repairing ? 1 : 0)}")))
        {
            if (GameHooks.TraceGameplay && item.PublishedWall?.Step != state.Step)
                log.LogInfo($"Co-op host wall id={id} stamp={stamp} raw={state.Raw} tier={state.Tier} step={state.Step} health={health:R}/{state.Max:R}.");
            item.PublishedWall = state;
        }
    }

    private static void ReceiveWallState(string[] p)
    {
        if (p.Length != 11 || !SkirmishOrders.Integer(p[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || replica.Robustness == null
            || !SkirmishOrders.Counter(p[4], out var stamp)
            || !SkirmishOrders.Integer(p[5], out var raw) || raw is < 0 or > byte.MaxValue
            || !SkirmishOrders.Integer(p[6], out var tier) || tier is < -1 or > short.MaxValue
            || !SkirmishOrders.Integer(p[7], out var step) || step is < -1 or > short.MaxValue
            || !SkirmishOrders.Scalar(p[8], out var max) || max < 0
            || !SkirmishOrders.Scalar(p[9], out var health) || health < 0 || p[10] is not ("0" or "1"))
        {
            SkirmishSync.FailSnapshotRow("invalid wall state or missing robustness component");
            return;
        }
        var state = new WallState((byte)raw, (short)tier, (short)step, max, health, p[10] == "1");
        QueueStructureUpdate(stamp, new StructureUpdate(id, health, state.Repairing, null, state));
    }

    private static bool ApplyWallState(int id, Replica replica, WallState state, long stamp)
    {
        if (stamp < replica.WallStamp || replica.Robustness == null || replica.Entity == null)
            return false;
        var piece = replica.Robustness;
        var entity = replica.Entity;
        var previous = replica.Wall;
        var refreshTier = !replica.WallVisualReady || previous?.Raw != state.Raw
            || previous?.Tier != state.Tier || previous?.Step != state.Step;
        var refreshMax = !entity._forcedMaxHealth || entity._currentForcedMaxHealth != state.Max;
        replica.WallStamp = stamp;
        replica.Wall = state;
        if (refreshTier)
            replica.WallVisualReady = false;
        piece._pieceRobustness = piece._previousRobustness = state.Raw;
        piece._currentTier = state.Tier;
        piece._cachedRobustnessStep = state.Step;
        // The stock forced-max setter also heals the piece. Set the verified cap fields before projecting HP.
        entity._currentForcedMaxHealth = state.Max;
        entity._forcedMaxHealth = true;
        ApplyHealth(id, replica, state.Health, feedback: true, refresh: refreshMax);
        if (GameHooks.TraceGameplay && (refreshTier || refreshMax))
            log.LogInfo($"Co-op guest wall id={id} stamp={stamp} raw={piece._pieceRobustness} tier={piece._currentTier} step={piece.GetCurrentBuiltRobustnessStep()} health={entity.GetCurrentHealth():R}/{entity.GetCurrentMaxHealth():R}.");
        return refreshTier;
    }

    internal static short? WallStep(PieceRobustness piece)
    {
        if (guest && piece != null && piece._myEntity is { } entity && entity != null
            && claimed.TryGetValue(entity.Pointer, out var id) && replicas.TryGetValue(id, out var replica))
            return replica.Wall?.Step;
        return null;
    }
}

internal static partial class SkirmishOrders
{
    private static bool AllowLocalWallState(PieceRobustness __instance) => SkirmishWorld.WallStep(__instance) == null;

    private static bool UseHostWallStep(PieceRobustness __instance, ref short __result)
    {
        if (SkirmishWorld.WallStep(__instance) is not { } step)
            return true;
        __result = step;
        return false;
    }
}
