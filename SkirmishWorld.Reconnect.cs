using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct StockAnchor(int Id, string Type, int Faction, int Rotation, Vector3 Position);
    private static readonly Queue<string> outgoingStockAnchors = new();
    private static readonly List<StockAnchor> incomingStockAnchors = new();
    private static readonly HashSet<int> anchoredForReconnect = new();
    private static readonly Dictionary<int, WorldEntity> reservedStock = new();
    private static readonly List<WorldEntity> staleStock = new();
    private static readonly List<WorldEntity> deletingStock = new();
    private static bool stockReconciled, stockPruneFailed, installingReplica, reconnectSpawnFailed;
    private static long presentedSnapshotStamp = -1;
    internal static bool StockAnchorsSent { get; private set; }
    internal static bool StockBaselineReady => stockReconciled && !stockPruneFailed
        && staleStock.Count == 0 && deletingStock.Count == 0;
    internal static long LastSnapshotStamp { get; private set; }

    internal static bool PresentedSnapshot(long stamp) => !reconnectSpawnFailed && presentedSnapshotStamp >= stamp;

    internal static void AttachReturningGuest(string id)
    {
        match = id;
        sequence = 0;
        nextRemovalSend = 0;
        nextEnemyFog = 0;
        performance?.Clear();
        pendingRemovals.Clear();
        pendingAnimations.Clear();
        ClearReconnectStock();
        CombatEffects.End();
        CombatEffects.Begin(id, connection, isGuest: false);
        foreach (var item in tracked.Values)
        {
            item.Sent = false;
            item.BeforeSpawn = null;
            item.Health = -1f;
            item.SentFogBand = -1;
            item.PublishedConstruction = null;
            item.NextConstructionProgress = 0f;
            item.PublishedProduction = item.PublishedRally = item.PublishedOrderGuide = null;
            item.PublishedWorkers = null;
            item.PublishedDeployment = null;
            item.PublishedImproved = false;
            item.Abilities = null;
        }
    }

    internal static void QueueStockAnchors()
    {
        foreach (var (id, item) in tracked)
        {
            if (item.Anchor is not { Type.Length: > 0 } anchor || item.Entity == null || !item.Entity.IsAlive()
                || item.Entity.GetFactionByte() != anchor.Faction || item.Entity.GetEntityType()?.name != anchor.Type)
                continue;
            var p = anchor.Position;
            outgoingStockAnchors.Enqueue(FormattableString.Invariant(
                $"match stock-anchor {match} {id} {anchor.Type} {anchor.Faction} {anchor.Rotation} {p.x:R} {p.y:R} {p.z:R}"));
            anchoredForReconnect.Add(id);
        }
    }

    internal static void PublishStockAnchors()
    {
        for (var count = 0; count < 96 && outgoingStockAnchors.TryPeek(out var packet); count++)
        {
            if (!connection.Send(packet))
                return;
            outgoingStockAnchors.Dequeue();
        }
        if (!StockAnchorsSent && outgoingStockAnchors.Count == 0)
            StockAnchorsSent = connection.Send($"match stock-baseline {match}");
    }

    internal static void ReceiveStockAnchor(string[] parts)
    {
        if (stockReconciled || incomingStockAnchors.Count >= 32768 || parts.Length != 10
            || !SkirmishOrders.Integer(parts[3], out var id) || id < 0 || parts[4].Length is < 1 or > 256
            || !SkirmishOrders.Integer(parts[5], out var faction) || faction is < 0 or > 255
            || !SkirmishOrders.Integer(parts[6], out var rotation)
            || (rotation != -1 && !Enum.IsDefined(typeof(Rotation), rotation))
            || !SkirmishOrders.TryPosition(parts, out var position, 7))
            return;
        incomingStockAnchors.Add(new StockAnchor(id, parts[4], faction, rotation, position));
    }

    internal static void ReconcileStockBaseline()
    {
        if (stockReconciled || GameHooks.World is not { } world || world == null)
            return;
        var candidates = new Dictionary<int, WorldEntity>();
        foreach (var entity in world.GetAllAliveWorldEntities())
        {
            if (IsReplicatedEntity(entity))
                candidates.TryAdd(entity.GetUniqueID(), entity);
        }

        foreach (var anchor in incomingStockAnchors)
        {
            if (reservedStock.ContainsKey(anchor.Id))
                continue;
            if (!candidates.TryGetValue(anchor.Id, out var existing) || !MatchesAnchor(existing, anchor))
                existing = candidates.Values.FirstOrDefault(entity => MatchesAnchor(entity, anchor));
            if (existing == null)
                continue;
            candidates.Remove(existing.GetUniqueID());
            reservedStock.Add(anchor.Id, existing);
        }
        staleStock.AddRange(candidates.Values);
        incomingStockAnchors.Clear();
        stockReconciled = true;
        log.LogInfo($"Co-op reconnect keeps {reservedStock.Count} stock entities and removes {staleStock.Count} stale stock entities.");
    }

    private static bool IsReplicatedEntity(WorldEntity entity) => entity != null
        && (entity.TryCast<UnitEntity>() != null || entity.IsPlayerEntity() && entity.TryCast<DiscreteEntity>() != null);

    private static bool MatchesAnchor(WorldEntity entity, StockAnchor anchor) => entity != null
        && entity.GetFactionByte() == anchor.Faction && entity.GetEntityType()?.name == anchor.Type
        && (entity.transform.position - anchor.Position).sqrMagnitude < 0.25f
        && (anchor.Rotation == -1 ? entity.TryCast<UnitEntity>() != null
            : entity.TryCast<DiscreteEntity>() is { } piece && (int)piece.GetDiscreteRotation() == anchor.Rotation);

    private static bool DiscardStockEntity(WorldEntity entity)
    {
        if (entity == null || !entity.IsAlive() || entity.CheckWillBeDestroyed())
            return true;
        try
        {
            entity.DestroyWorldEntity();
            if (entity == null || !entity.IsAlive() || entity.CheckWillBeDestroyed())
                return true;
            log.LogWarning($"Co-op could not remove stale stock entity {entity.GetUniqueID()} for reconnect.");
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op could not remove stale stock entity for reconnect: {error.Message}");
        }
        connection.SetStatus("Could not restore the Skirmish. Return to the menu to rejoin again.");
        return false;
    }

    internal static void PruneGuestStock()
    {
        deletingStock.RemoveAll(entity => entity == null);
        if (staleStock.Count == 0)
            return;
        var count = Math.Min(64, staleStock.Count);
        for (var i = 0; i < count; i++)
        {
            var entity = staleStock[i];
            if (!DiscardStockEntity(entity))
                stockPruneFailed = true;
            else if (entity != null)
                deletingStock.Add(entity);
        }
        staleStock.RemoveRange(0, count);
    }

    private static void ClearReconnectStock()
    {
        outgoingStockAnchors.Clear();
        incomingStockAnchors.Clear();
        anchoredForReconnect.Clear();
        reservedStock.Clear();
        staleStock.Clear();
        deletingStock.Clear();
        StockAnchorsSent = stockReconciled = stockPruneFailed = installingReplica = reconnectSpawnFailed = false;
        presentedSnapshotStamp = -1;
        LastSnapshotStamp = 0;
    }
}
