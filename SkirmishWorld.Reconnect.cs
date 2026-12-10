using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct StockAnchor(int Id, string Type, int Faction, int Rotation, Vector3 Position);
    private readonly record struct StockCandidate(WorldEntity Entity, StockAnchor Anchor);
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

    internal static bool SnapshotApplied(long stamp, HashSet<int> roster)
    {
        if (reconnectSpawnFailed || presentedSnapshotStamp < stamp || roster.Count != replicas.Count
            || pendingWorkerAssignments.Count != 0 || pendingRallyMarkers.Count != 0
            || (structureUpdates.TryPeek(out _, out var update) && update.Stamp <= stamp))
            return false;
        foreach (var id in roster)
        {
            if (!replicas.TryGetValue(id, out var replica) || replica.Entity == null)
                return false;
            if (replica.Unit && (replica.Shown is not { } pose || pose.Stamp != stamp
                || (replica.Entity.transform.position - pose.Position).sqrMagnitude > 0.0001f
                || Quaternion.Angle(replica.Entity.transform.rotation, pose.Facing) > 0.1f))
                return false;
            if (replica.Robustness != null && (!replica.WallVisualReady || replica.Wall is not { } wall || replica.Robustness._currentTier != wall.Tier
                || replica.Robustness._pieceRobustness != wall.Raw || replica.Robustness.GetCurrentBuiltRobustnessStep() != wall.Step
                || MathF.Abs(replica.Entity.GetCurrentHealth() - wall.Health) > 0.01f
                || MathF.Abs(replica.Entity.GetCurrentMaxHealth() - wall.Max) > 0.01f))
                return false;
        }
        return true;
    }

    internal static void TraceSnapshotPoses(long stamp)
    {
        if (!GameHooks.TraceGameplay)
            return;
        foreach (var (id, replica) in replicas.Where(pair => pair.Value.Unit && pair.Value.Entity != null).Take(8))
        {
            var entity = replica.Entity.Cast<UnitEntity>();
            var root = entity.transform.position;
            var body = entity.GetNavAgent()?.visualTransform;
            var collider = entity.GetComponentInChildren<Collider>();
            log.LogInfo($"Co-op guest snapshot pose id={id} stamp={stamp} host={replica.Shown?.Position} root={root}"
                + $" colliderCenter={(collider == null ? (Vector3?)null : collider.bounds.center)} bodyRoot={(body == null ? (Vector3?)null : body.position)}.");
        }
    }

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
            item.PublishedWall = null;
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

    internal static bool PublishStockAnchors()
    {
        var progressed = false;
        for (var count = 0; count < 96 && outgoingStockAnchors.TryPeek(out var packet); count++)
        {
            if (!connection.Send(packet))
                return progressed;
            outgoingStockAnchors.Dequeue();
            progressed = true;
        }
        if (!StockAnchorsSent && outgoingStockAnchors.Count == 0)
        {
            StockAnchorsSent = connection.Send($"match stock-baseline {match}");
            progressed |= StockAnchorsSent;
        }
        return progressed;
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
        var candidates = new Dictionary<int, StockCandidate>();
        foreach (var entity in world.GetAllAliveWorldEntities())
        {
            if (IsReplicatedEntity(entity))
            {
                var rotation = entity.TryCast<DiscreteEntity>() is { } piece ? (int)piece.GetDiscreteRotation() : -1;
                var id = entity.GetUniqueID();
                candidates.TryAdd(id, new StockCandidate(entity, new StockAnchor(id, entity.GetEntityType()?.name,
                    entity.GetFactionByte(), rotation, entity.transform.position)));
            }
        }

        var unresolved = new List<StockAnchor>();
        foreach (var anchor in incomingStockAnchors)
        {
            if (reservedStock.ContainsKey(anchor.Id))
                continue;
            if (!candidates.TryGetValue(anchor.Id, out var existing) || !MatchesAnchor(existing.Anchor, anchor))
            {
                unresolved.Add(anchor);
                continue;
            }
            candidates.Remove(existing.Anchor.Id);
            reservedStock.Add(anchor.Id, existing.Entity);
        }

        var byKind = candidates.Values.ToLookup(item => (item.Anchor.Type, item.Anchor.Faction, item.Anchor.Rotation));
        var proposals = new Dictionary<int, StockCandidate>();
        var claims = new Dictionary<int, int>();
        foreach (var anchor in unresolved)
        {
            var count = 0;
            StockCandidate proposal = default;
            foreach (var candidate in byKind[(anchor.Type, anchor.Faction, anchor.Rotation)])
            {
                if (!MatchesAnchor(candidate.Anchor, anchor))
                    continue;
                count++;
                proposal = candidate;
                claims[candidate.Anchor.Id] = claims.GetValueOrDefault(candidate.Anchor.Id) + 1;
            }
            if (count == 1)
                proposals.TryAdd(anchor.Id, proposal);
        }
        foreach (var (hostId, candidate) in proposals)
        {
            if (claims[candidate.Anchor.Id] != 1)
                continue;
            candidates.Remove(candidate.Anchor.Id);
            reservedStock.Add(hostId, candidate.Entity);
        }
        staleStock.AddRange(candidates.Values.Select(candidate => candidate.Entity));
        incomingStockAnchors.Clear();
        stockReconciled = true;
        log.LogInfo($"Co-op reconnect keeps {reservedStock.Count} stock entities and removes {staleStock.Count} stale stock entities.");
    }

    private static bool IsReplicatedEntity(WorldEntity entity) => entity != null
        && (entity.TryCast<UnitEntity>() != null || entity.IsPlayerEntity() && entity.TryCast<DiscreteEntity>() != null);

    private static bool MatchesAnchor(StockAnchor candidate, StockAnchor anchor) =>
        candidate.Faction == anchor.Faction && candidate.Type == anchor.Type && candidate.Rotation == anchor.Rotation
        && (candidate.Position - anchor.Position).sqrMagnitude < 0.25f;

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
