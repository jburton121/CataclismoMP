using System.Text;
using Debug = System.Diagnostics.Debug;
using BepInEx.Logging;
using DigitalSun.Castle;
using FoW;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private const int BatchLimit = 480;
    private const int MotionHeader = 7;
    private const int MotionRow = 12;
    private static readonly Dictionary<int, HostEntity> tracked = new();
    private static readonly HashSet<int> removals = new();
    private static readonly Dictionary<int, string> pendingRemovals = new();
    private static readonly Dictionary<int, Replica> replicas = new();
    private static readonly Dictionary<IntPtr, int> claimed = new();
    private static readonly HashSet<(int Id, ReplicaMutation Operation)> tracedBlockedMutations = new();
    private static readonly Dictionary<int, Faction> factions = new();
    private static readonly Queue<(int Id, AnimationSample Sample)> pendingAnimations = new();
    private static readonly PresentationClock presentation = new();
    private static SteamLobby connection;
    private static Il2CppSystem.Action<WorldEntity> applyImprovedReplica;
    private static ManualLogSource log;
    private static string match;
    private static bool guest;
    private static int sequence;
    private static float nextRemovalSend;
    private static float stopTraceUntil;
    private static bool bindingMovedUnit;
    private static (IntPtr Entity, ReplicaMutation Operation) authorizedMutation;
    internal static int StateSequence => sequence;
    internal static int PendingRemovals => pendingRemovals.Count;
    internal static bool PublishingAnimation => !guest && match != null && SkirmishSync.HostCanPublish && !SkirmishSync.HostResynchronizing;
    internal static bool PresentingConstruction { get; private set; }
    internal static long Timestamp => (long)(Time.realtimeSinceStartupAsDouble * 1000);

    internal enum ReplicaMutation { Health, Removal, Stress, Attack }

    private readonly record struct MotionPose(long Stamp, Vector3 Position, Quaternion Facing, float? Health, int ContactTarget = -1);
    private readonly record struct ConstructionProgress(ConstructionState State, long Remaining);

    private sealed class HostEntity(WorldEntity entity, bool initial, bool unit)
    {
        internal readonly WorldEntity Entity = entity;
        internal readonly bool Initial = initial;
        internal readonly StockAnchor? Anchor = initial && (!unit || GameHooks.Level?._isFreshNewScenario == true)
            ? new StockAnchor(entity.GetUniqueID(), entity.GetEntityType()?.name, entity.GetFactionByte(),
                unit ? -1 : (int)entity.Cast<DiscreteEntity>().GetDiscreteRotation(), entity.transform.position)
            : null;
        internal readonly bool Unit = unit;
        internal readonly FogOfWarEvents Fog = GetEnemyFog(entity, unit);
        internal int SentFogBand = -1;
        internal readonly AutomaticBuildableComponent Buildable = unit ? null : entity.SafeGetAutonomousComponent<AutomaticBuildableComponent>();
        internal readonly SupplyChainResourceGathererComponent Gatherer = unit ? null : entity.SafeGetAutonomousComponent<SupplyChainResourceGathererComponent>();
        internal readonly AutomaticRepairableComponent Repairable = unit ? null : entity.SafeGetAutonomousComponent<AutomaticRepairableComponent>();
        internal readonly ProductionComponent Producer = unit ? null : entity.SafeGetAutonomousComponent<ProductionComponent>();
        internal readonly ImproveEntityComponent Improvement = unit ? null : entity.SafeGetAutonomousComponent<ImproveEntityComponent>();
        internal readonly PieceRobustness Robustness = FindRobustness(entity, unit);
        internal WallState? PublishedWall;
        internal ProductionCatalog ProductionRecipes;
        internal string PublishedProduction;
        internal string PublishedRally;
        internal WorkerAssignment? PublishedWorkers;
        internal bool PublishedImproved;
        internal bool ProductionPacketTooLarge;
        internal int AttackGuideTarget = -1;
        internal GridOrder? GridMove;
        internal string PublishedOrderGuide;
        internal DeploymentSample? PublishedDeployment;
        internal Dictionary<Ability, AbilityBinding> Abilities;
        internal ConstructionProgress? PublishedConstruction;
        internal float NextConstructionProgress;
        internal bool Sent;
        internal float Health = -1f;
        internal bool Repairing;
        internal UnitAnimation Animation;
        internal List<AnimationSample> BeforeSpawn;
        internal CombatEffects.DeathKind Death;
        internal AnimationType DeathClip;
    }

    private sealed class Replica(WorldEntity entity, bool unit, int hostId)
    {
        internal readonly WorldEntity Entity = entity;
        internal readonly bool Unit = unit;
        internal readonly FogOfWarEvents Fog = GetEnemyFog(entity, unit);
        internal readonly AutomaticBuildableComponent Buildable = unit ? null : entity.SafeGetAutonomousComponent<AutomaticBuildableComponent>();
        internal readonly SupplyChainResourceGathererComponent Gatherer = unit ? null : entity.SafeGetAutonomousComponent<SupplyChainResourceGathererComponent>();
        internal readonly AutomaticRepairableComponent Repairable = unit ? null : entity.SafeGetAutonomousComponent<AutomaticRepairableComponent>();
        internal readonly ProductionComponent Producer = unit ? null : entity.SafeGetAutonomousComponent<ProductionComponent>();
        internal readonly PieceRobustness Robustness = FindRobustness(entity, unit);
        internal WallState? Wall;
        internal long WallStamp = -1;
        internal bool WallVisualReady;
        internal ProductionCatalog ProductionRecipes;
        internal bool ProductionCatalogMismatch;
        internal int Sequence;
        internal long LastStopTraceStamp = -1;
        internal (int Order, long Stamp)? GridArrival;
        internal OrderGuide Guide;
        internal DeploymentSample? Deployment;
        internal Queue<(long Stamp, DeploymentSample Sample)> PendingDeployment;
        internal RangeSample? PresentedRange;
        internal Dictionary<Ability, AbilityBinding> Abilities;
        internal readonly SortedList<long, MotionPose> Motion = new();
        internal MotionPose? Shown;
        internal readonly UnitAnimation Animation = unit ? new UnitAnimation(entity, hostId) : null;
    }

    internal static void Begin(string id, SteamLobby lobby, bool isGuest, ManualLogSource logger)
    {
        match = id;
        connection = lobby;
        guest = isGuest;
        log = logger;
        CombatEffects.Begin(id, lobby, isGuest);
        if (!guest && GameHooks.World is { } world)
        {
            foreach (var entity in world.GetAllAliveWorldEntities())
                Add(entity, initial: true);
            log.LogInfo($"Co-op world snapshot includes {tracked.Count} entities.");
        }
    }

    internal static void End()
    {
        match = null;
        ClearReconnectStock();
        performance?.Clear();
        sequence = 0;
        nextRemovalSend = 0f;
        nextEnemyFog = 0d;
        stopTraceUntil = 0f;
        bindingMovedUnit = false;
        tracked.Clear();
        auditedUpgradeProducers.Clear();
        pendingRallyMarkers.Clear();
        removals.Clear();
        pendingRemovals.Clear();
        foreach (var replica in replicas.Values)
        {
            SkirmishFog.ForgetEnemy(replica.Fog);
            ClearProductionQueue(replica);
            replica.Guide?.Dispose();
        }
        ClearOrderGuideMaterial();
        ClearWorkVisuals();
        pendingWorkerAssignments.Clear();
        replicas.Clear();
        claimed.Clear();
        tracedBlockedMutations.Clear();
        authorizedMutation = default;
        factions.Clear();
        pendingAnimations.Clear();
        structureUpdates.Clear();
        queuedStructureRemovals.Clear();
        structureUpdateOrder = 0;
        presentation.Clear();
        HorrorVisuals.Clear();
        UnitAnimation.Reset();
        CombatEffects.End();
    }

    internal static void Add(WorldEntity entity, bool initial = false)
    {
        if (guest && stockReconciled && !installingReplica && IsReplicatedEntity(entity) && !IsReplica(entity))
            staleStock.Add(entity);
        if (match == null || guest || entity == null)
            return;
        var unit = entity.TryCast<UnitEntity>() != null;
        if (!unit && (!entity.IsPlayerEntity() || entity.TryCast<DiscreteEntity>() == null))
            return;
        var id = entity.GetUniqueID();
        if (id >= 0 && !pendingRemovals.ContainsKey(id))
            tracked.TryAdd(id, new HostEntity(entity, initial, unit));
    }

    internal static void Remove(WorldEntity entity)
    {
        if (match == null || guest || entity == null)
            return;
        var id = entity.GetUniqueID();
        if (!tracked.Remove(id, out var item))
            return;
        SkirmishOrders.RetireRecycleCancellation(id);
        HorrorVisuals.Untrack(id);
        if (!item.Sent && !anchoredForReconnect.Remove(id))
            return;
        anchoredForReconnect.Remove(id);
        var row = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (item.Death == CombatEffects.DeathKind.Dismissal)
            row += ",dismissed";
        else if (item.Death != CombatEffects.DeathKind.None)
        {
            try
            {
                var p = entity.transform.position;
                var facing = entity.transform.eulerAngles.y;
                var sampled = item.Animation?.Capture();
                var clip = sampled is { Kind: UnitAnimation.Baked } && UnitAnimation.IsDeathClip((AnimationType)sampled.Value.Clip)
                    ? (AnimationType)sampled.Value.Clip : item.DeathClip;
                row = FormattableString.Invariant($"{id},{(int)item.Death},{(int)clip},{p.x:F3},{p.y:F3},{p.z:F3},{facing:F2}");
            }
            catch (Exception error)
            {
                log.LogWarning($"Co-op host could not sample death pose for {id}: {error.Message}");
            }
        }
        pendingRemovals.Add(id, FormattableString.Invariant($"{Timestamp}:{row}"));
    }

    internal static void MarkDeath(WorldEntity entity, CombatEffects.DeathKind kind)
    {
        if (guest || match == null || entity == null || !tracked.TryGetValue(entity.GetUniqueID(), out var item))
            return;
        if (item.Death == CombatEffects.DeathKind.Dismissal)
            return;
        if (item.Death != CombatEffects.DeathKind.Collapse)
            item.Death = kind;
        if (item.Unit)
            item.DeathClip = item.Animation?.FindDeathClip() ?? AnimationType.Death01;
    }

    internal static void MarkDismissal(UnitEntity unit)
    {
        var id = unit.GetUniqueID();
        if (tracked.TryGetValue(id, out var item))
        {
            item.Death = CombatEffects.DeathKind.Dismissal;
            log.LogInfo($"Co-op host dismissing unit {id}.");
        }
    }

    internal static WorldEntity FindReplica(int hostId) =>
        replicas.TryGetValue(hostId, out var item) ? item.Entity : null;

    internal static void RecordAnimationTransition(BakedCastleAnimatorComponent component)
    {
        if (!PublishingAnimation)
            return;
        try
        {
            var entity = component._myWorldEntity;
            if (entity == null || !tracked.TryGetValue(entity.GetUniqueID(), out var item) || !item.Unit)
                return;
            var id = entity.GetUniqueID();
            item.Animation ??= new UnitAnimation(entity, id);
            if (!item.Animation.Matches(component))
                return;
            var clock = GameHooks.Level?._timeManager;
            if (clock == null)
                return;
            var sample = item.Animation.CaptureNetwork(Timestamp, clock.GetScaledGameTimeTicks(), transition: true);
            if (sample.Instance == 0)
                return;
            if (!item.Sent)
            {
                item.BeforeSpawn ??= new();
                if (item.BeforeSpawn.Count == 8)
                    item.BeforeSpawn.RemoveAt(0);
                item.BeforeSpawn.Add(sample);
                return;
            }
            QueueAnimation(id, sample);
            item.Animation.TraceTransition("host", sample, sample.Phase, sample.Stamp);
        }
        catch (Exception error)
        {
            log.LogDebug($"Co-op animation transition could not be captured: {error.Message}");
        }
    }

    private static void QueueAnimation(int id, AnimationSample sample)
    {
        if (pendingAnimations.Count >= 2048)
            pendingAnimations.Dequeue();
        pendingAnimations.Enqueue((id, sample));
    }

    internal static void SendAnimations()
    {
        if (!PublishingAnimation || pendingAnimations.Count == 0)
            return;
        var now = Timestamp;
        while (pendingAnimations.TryPeek(out var queued) && queued.Sample.Stamp < now - 1500)
            pendingAnimations.Dequeue();
        var prefix = $"match anim {match}";
        var message = new StringBuilder(BatchLimit);
        for (var batch = 0; batch < 8 && pendingAnimations.Count > 0; batch++)
        {
            message.Clear().Append(prefix);
            var count = 0;
            foreach (var (id, sample) in pendingAnimations)
            {
                var row = FormattableString.Invariant(
                    $" {id} {sample.Stamp} {sample.Ticks} {sample.Instance} {sample.Kind} {sample.Clip} {sample.Phase:R} {sample.Rate:R} {(sample.Loop ? 1 : 0)}");
                Debug.Assert(prefix.Length + row.Length <= BatchLimit);
                if (message.Length + row.Length > BatchLimit)
                    break;
                message.Append(row);
                count++;
            }
            if (count == 0 || !connection.Send(message.ToString()))
                return;
            for (var i = 0; i < count; i++)
                pendingAnimations.Dequeue();
        }
    }

    internal static bool TryGetPlayerUnit(WorldEntity selected, out int id)
    {
        id = 0;
        if (!IsPlayerUnit(selected))
            return false;
        foreach (var entry in replicas)
        {
            if (entry.Value.Entity == null || entry.Value.Entity.Pointer != selected.Pointer)
                continue;
            id = entry.Key;
            return true;
        }
        return false;
    }

    internal static WorldEntity FindHostPlayerUnit(int id) =>
        tracked.TryGetValue(id, out var item) && item.Unit && IsPlayerUnit(item.Entity) ? item.Entity : null;

    internal static void TraceStopPositions()
    {
        if (GameHooks.TraceGameplay)
            stopTraceUntil = Time.realtimeSinceStartup + 3f;
    }

    internal static bool TryGetPlayerStructureId(DiscreteEntity entity, out int id)
    {
        id = 0;
        return entity != null && entity.IsAlive() && entity.IsPlayerEntity()
            && claimed.TryGetValue(entity.Pointer, out id)
            && replicas.TryGetValue(id, out var replica) && !replica.Unit;
    }

    internal static WorldEntity FindHostPlayerStructure(int id) =>
        tracked.TryGetValue(id, out var item) && !item.Unit && item.Sent && item.Entity != null
        && item.Entity.IsAlive() && item.Entity.IsPlayerEntity() ? item.Entity : null;

    internal static bool TryGetHostPlayerStructure(int id, out WorldEntity entity, out AutomaticBuildableComponent buildable)
    {
        entity = FindHostPlayerStructure(id);
        buildable = entity != null ? tracked[id].Buildable : null;
        return buildable != null;
    }

    internal static bool IsReplica(WorldEntity entity) => entity != null && claimed.ContainsKey(entity.Pointer);

    internal static bool AllowReplicaMutation(WorldEntity entity, ReplicaMutation operation)
    {
        if (!SkirmishSync.IsGuestMatch || entity is null)
            return true;
        var pointer = entity.Pointer;
        if (!claimed.TryGetValue(pointer, out var id) || authorizedMutation == (pointer, operation))
            return true;
        if (GameHooks.TraceGameplay && tracedBlockedMutations.Add((id, operation)))
            log.LogInfo($"Co-op guest blocked local {operation} time={Timestamp} host id={id}.");
        return false;
    }

    private static bool IsPlayerUnit(WorldEntity entity) =>
        entity != null && entity.IsPlayerEntity() && entity.IsAlive() && entity.TryCast<UnitEntity>() != null;

    internal static bool SendState(bool forceReliable = false)
    {
        if (guest || match == null || !connection.HasCompatiblePeer)
            return false;

        if (pendingRemovals.Count > 0 && (forceReliable || Time.realtimeSinceStartup >= nextRemovalSend))
        {
            nextRemovalSend = Time.realtimeSinceStartup + 0.75f;
            var prefix = $"match remove {match}";
            var message = new StringBuilder(prefix);
            foreach (var row in pendingRemovals.Values)
            {
                if (message.Length + row.Length + 1 > BatchLimit)
                {
                    connection.Send(message.ToString());
                    message.Clear().Append(prefix);
                }
                message.Append(' ').Append(row);
            }
            if (message.Length > prefix.Length)
                connection.Send(message.ToString());
        }

        var clock = GameHooks.Level?._timeManager;
        if (clock == null)
            return false;
        var improvementsQueued = true;
        var stamp = Timestamp;
        LastSnapshotStamp = stamp;
        var ticks = clock.GetScaledGameTimeTicks();
        var header = FormattableString.Invariant($"match units {match} {++sequence} {stamp} {ticks} {Time.timeScale:R}");
        var batch = new StringBuilder(header);
        var workHeader = FormattableString.Invariant($"match work {match} {stamp} {ticks}");
        var work = new StringBuilder(workHeader);
        var rosterHeader = $"match snapshot-roster {match}";
        var roster = forceReliable ? new StringBuilder(rosterHeader) : null;
        // A reliable snapshot each second lets each unit recover after lost motion packets.
        var reliable = forceReliable || sequence % 4 == 1;
        var snapshotSent = false;
        foreach (var (id, item) in tracked)
        {
            var entity = item.Entity;
            if (entity == null || !entity.IsAlive())
                continue;
            var transform = entity.transform;
            var health = Mathf.Max(0f, entity.GetCurrentHealth());
            if (!float.IsFinite(health))
            {
                if (forceReliable)
                    return false;
                continue;
            }
            if (roster != null)
            {
                if (roster.Length + 12 > BatchLimit)
                {
                    if (!connection.Send(roster.ToString()))
                        return false;
                    roster.Clear().Append(rosterHeader);
                }
                roster.Append(System.Globalization.CultureInfo.InvariantCulture, $" {id}");
            }
            var facing = transform.eulerAngles.y;
            if (!item.Sent)
            {
                var type = entity.GetEntityType()?.name;
                if (string.IsNullOrEmpty(type))
                {
                    if (forceReliable)
                        return false;
                    continue;
                }
                var rotation = item.Unit ? -1 : (int)entity.Cast<DiscreteEntity>().GetDiscreteRotation();
                var p = transform.position;
                var verb = item.Initial ? "existing" : "spawn";
                var fog = ReadFogValue(item.Fog);
                var improved = !item.Unit && GameHooks.IsImprovedPiece(entity);
                item.Sent = connection.Send(FormattableString.Invariant(
                    $"match {verb} {match} {id} {type} {entity.GetFactionByte()} {rotation} {facing:F2} {p.x:R} {p.y:R} {p.z:R} {health:R} {fog} {(improved ? 1 : 0)}"));
                if (!item.Sent)
                {
                    if (forceReliable)
                        return false;
                    continue;
                }
                item.PublishedImproved = improved;
                item.SentFogBand = FogBand(item.Fog, fog);
                if (GameHooks.TraceGameplay && !item.Initial && !item.Unit)
                    log.LogInfo($"Co-op host structure id={id} type={type} rotation={(Rotation)rotation} position={p} improved={improved}");
                if (item.Unit)
                {
                    item.Animation ??= new UnitAnimation(entity, id);
                    item.Animation.TraceRegistration();
                    if (GameHooks.TraceGameplay && entity.GetEntityMind()?.TryCast<EnemyEntityMind>() != null)
                        HorrorVisuals.Track(id, entity, entity.Cast<UnitEntity>().GetNavAgent(), guest: false);
                }
                if (item.BeforeSpawn != null)
                {
                    foreach (var pending in item.BeforeSpawn)
                    {
                        QueueAnimation(id, pending);
                        item.Animation.TraceTransition("host", pending, pending.Phase, pending.Stamp);
                    }
                    item.BeforeSpawn = null;
                }
                item.Health = health;
                if (!item.Initial)
                    log.LogInfo($"Co-op host registered {type} id={id}.");
            }
            if (entity.IsPlayerEntity())
                SendAbilityStates(id, item, stamp, ticks);
            if (!item.Unit)
            {
                improvementsQueued &= SendImprovementState(id, item);
                SendConstruction(id, item);
                SendWorkerAssignment(id, item);
                if (!forceReliable)
                    SendWorkers(work, workHeader, id, item);
                SendProductionQueue(id, item);
                SendRallyState(id, item);
                var repairing = item.Repairable?.isRepairing == true;
                if (item.Robustness != null)
                    SendWallState(id, item, stamp, health, repairing);
                else if ((item.Health != health || item.Repairing != repairing) && connection.Send(FormattableString.Invariant(
                    $"match health {match} {id} {health:R} {(repairing ? 1 : 0)} {stamp}")))
                {
                    if (GameHooks.TraceGameplay && item.Health != health)
                        log.LogInfo(FormattableString.Invariant($"Co-op host structure health time={stamp} id={id} before={item.Health:R} after={health:R}."));
                    if (GameHooks.TraceGameplay && item.Repairing != repairing)
                        log.LogInfo($"Co-op host repair id={id} active={repairing} health={health:R}");
                    item.Health = health;
                    item.Repairing = repairing;
                }
                continue;
            }
            var position = transform.position;
            if (entity.IsPlayerEntity())
            {
                SendOrderGuide(id, item);
                SendDeployment(id, item, stamp);
            }
            if (Time.realtimeSinceStartup < stopTraceUntil && entity.IsPlayerEntity())
                LogStopPosition("host", id, stamp, position);
            item.Animation ??= new UnitAnimation(entity, id);
            var sample = item.Animation.CaptureNetwork(stamp, ticks);
            var pose = forceReliable
                ? FormattableString.Invariant($" {id} {position.x:R} {position.y:R} {position.z:R} {facing:R} {health:R}")
                : FormattableString.Invariant($" {id} {position.x:F2} {position.y:F2} {position.z:F2} {facing:F1} {health:F2}");
            var row = pose + FormattableString.Invariant(
                $" {sample.Instance} {sample.Kind} {sample.Clip} {sample.Phase:F3} {sample.Rate:F3} {(sample.Loop ? 1 : 0)}");
            Debug.Assert(header.Length + row.Length <= BatchLimit);
            if (batch.Length + row.Length > BatchLimit)
            {
                snapshotSent |= connection.Send(batch.ToString(), reliable);
                batch.Clear().Append(header);
            }
            batch.Append(row);
        }
        snapshotSent |= connection.Send(batch.ToString(), reliable);
        if (roster != null && roster.Length > rosterHeader.Length && !connection.Send(roster.ToString()))
            return false;
        if (forceReliable)
            SendEnemyFog(Time.realtimeSinceStartupAsDouble, force: true);
        performance?.ObserveSnapshot(ticks, snapshotSent);
        if (work.Length > workHeader.Length)
            connection.Send(work.ToString(), reliable: false);
        return improvementsQueued;
    }

    private static void SendConstruction(int id, HostEntity item)
    {
        if (item.Buildable == null)
            return;
        var state = item.Buildable.GetMyConstructionState();
        if (!ReplicatedConstructionState(state))
            return;
        var remaining = state switch
        {
            ConstructionState.Planned or ConstructionState.Assembling => item.Buildable.GetRemainingBuildingTime(),
            ConstructionState.Dismantling => item.Buildable.GetRemainingDismantlingTime(),
            _ => 0L
        };
        remaining = Math.Max(0, remaining);
        var next = new ConstructionProgress(state, remaining);
        var now = Time.realtimeSinceStartup;
        if (item.PublishedConstruction == next
            || (item.PublishedConstruction?.State == state && now < item.NextConstructionProgress))
            return;
        if (!connection.Send(FormattableString.Invariant($"match construction {match} {id} {(int)state} {remaining}")))
            return;
        if (GameHooks.TraceGameplay && item.PublishedConstruction?.State != state)
            log.LogInfo($"Co-op host construction id={id} state={state} remaining={remaining}");
        item.PublishedConstruction = next;
        item.NextConstructionProgress = now + 0.25f;
    }

    private static bool ReplicatedConstructionState(ConstructionState state) =>
        state is ConstructionState.Planned or ConstructionState.Assembling or ConstructionState.Built
            or ConstructionState.Deprecated or ConstructionState.Dismantling;

    private static void ApplyConstruction(int id, Replica replica, ConstructionState state, long remaining)
    {
        var buildable = replica.Buildable;
        if (buildable == null)
            return;
        if (buildable._currentCoroutineUpdate is { } ongoing)
        {
            buildable.StopCoroutine(ongoing);
            buildable._currentCoroutineUpdate = null;
        }
        var before = buildable.GetMyConstructionState();
        if (state == ConstructionState.Assembling)
            assembling[id] = buildable;
        if (before != state)
        {
            PresentingConstruction = true;
            try
            {
                switch (state)
                {
                    case ConstructionState.Planned: buildable.InitialisePieceAsPlanned(); break;
                    case ConstructionState.Assembling: buildable.InitialisePieceAsAssembling(); break;
                    case ConstructionState.Built: buildable.InitialisePieceAsBuilt(); break;
                    case ConstructionState.Deprecated: buildable.InitialisePieceAsDeprecated(); break;
                    case ConstructionState.Dismantling: buildable.InitialisePieceAsDismantling(); break;
                }
            }
            finally
            {
                PresentingConstruction = false;
            }
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest construction host id={id} {before} -> {buildable.GetMyConstructionState()} remaining={remaining}");
        }
        if (state != ConstructionState.Assembling)
            assembling.Remove(id);
        if (state == ConstructionState.Dismantling)
            buildable.SetRemainingDismantlingTime(remaining);
        else if (state != ConstructionState.Deprecated)
            buildable.SetRemainingBuildingTime(remaining);
    }

    internal static bool Receive(string[] parts)
    {
        if (!guest || match == null)
            return false;
        switch (parts[1])
        {
            case "work":
                ReceiveWorkers(parts);
                return true;
            case "worker-assignment":
                ReceiveWorkerAssignment(parts);
                return true;
            case "existing":
            case "spawn":
                if (parts.Length == 14 && SkirmishOrders.Integer(parts[3], out var id) && id >= 0
                    && SkirmishOrders.Integer(parts[5], out var faction) && faction is >= 0 and <= 255
                    && SkirmishOrders.Integer(parts[6], out var rotation)
                    && (rotation == -1 || Enum.IsDefined(typeof(Rotation), rotation))
                    && SkirmishOrders.Scalar(parts[7], out var facing)
                    && SkirmishOrders.TryPosition(parts, out var position, start: 8)
                    && SkirmishOrders.Scalar(parts[11], out var health) && health >= 0
                    && SkirmishOrders.Integer(parts[12], out var initialFog) && initialFog is >= -1 and <= 255
                    && (parts[13] == "0" || (parts[13] == "1" && rotation != -1)))
                {
                    installingReplica = true;
                    try
                    {
                        Spawn(id, parts[4], faction, rotation, facing, position, health, parts[1] == "existing", initialFog, parts[13] == "1");
                        if (SkirmishSync.GuestRejoining && !replicas.ContainsKey(id) && !removals.Contains(id))
                        {
                            reconnectSpawnFailed = true;
                            SkirmishSync.FailSnapshotRow($"entity {id} could not be installed");
                            connection.SetStatus("Could not restore a match entity. Return to the menu to rejoin again.");
                        }
                    }
                    catch (Exception error)
                    {
                        reconnectSpawnFailed = true;
                        SkirmishSync.FailSnapshotRow($"entity {id} could not be installed");
                        log.LogWarning($"Co-op guest spawn failed for {parts[4]} id={id}: {error.Message}");
                    }
                    finally
                    {
                        installingReplica = false;
                    }
                }
                else
                    SkirmishSync.FailSnapshotRow("invalid entity row");
                return true;
            case "enemy-fog":
                ReceiveEnemyFog(parts);
                return true;
            case "units":
                if (parts.Length >= MotionHeader && (parts.Length - MotionHeader) % MotionRow == 0
                    && SkirmishOrders.Integer(parts[3], out var tick) && tick > 0
                    && SkirmishOrders.Counter(parts[4], out var stamp) && SkirmishOrders.Counter(parts[5], out var ticks)
                    && SkirmishOrders.Scalar(parts[6], out var hostScale) && hostScale is >= 0f and <= 16f)
                {
                    if (tick > sequence)
                    {
                        sequence = tick;
                        performance?.ObserveSnapshot(ticks, delivered: true);
                        presentation.Observe(stamp, ticks, hostScale, Timestamp);
                    }
                    ApplyMotion(parts, tick, stamp, ticks);
                }
                return true;
            case "anim":
                if (parts.Length >= 12 && (parts.Length - 3) % 9 == 0)
                    for (var i = 3; i < parts.Length; i += 9)
                        if (SkirmishOrders.Integer(parts[i], out var actor) && replicas.TryGetValue(actor, out var replica)
                            && SkirmishOrders.Counter(parts[i + 1], out var when) && SkirmishOrders.Counter(parts[i + 2], out var at)
                            && TryAnimation(parts, i + 3, when, at, true, out var sample))
                            replica.Animation?.Queue(sample);
                return true;
            case "health":
                if (parts.Length == 7 && SkirmishOrders.Integer(parts[3], out var damaged)
                    && replicas.TryGetValue(damaged, out var target) && !target.Unit
                    && SkirmishOrders.Scalar(parts[4], out var current) && current >= 0 && parts[5] is "0" or "1"
                    && SkirmishOrders.Counter(parts[6], out var healthStamp))
                    QueueStructureUpdate(healthStamp, new StructureUpdate(damaged, current, parts[5] == "1", null));
                return true;
            case "contact":
                ReceiveContact(parts);
                return true;
            case "production":
                try
                {
                    ReceiveProductionQueue(parts);
                }
                catch (Exception error)
                {
                    SkirmishSync.FailSnapshotRow($"production queue: {error.Message}");
                    log.LogWarning($"Co-op guest production update failed: {error.Message}");
                }
                return true;
            case "rally-state":
                try
                {
                    ReceiveRallyState(parts);
                }
                catch (Exception error)
                {
                    SkirmishSync.FailSnapshotRow($"rally state: {error.Message}");
                    log.LogWarning($"Co-op guest rally presentation failed: {error.Message}");
                }
                return true;
            case "improved":
                ReceiveImprovementState(parts);
                return true;
            case "wall":
                ReceiveWallState(parts);
                return true;
            case "guide":
                ReceiveOrderGuide(parts);
                return true;
            case "deployment":
                ReceiveDeployment(parts);
                return true;
            case "ability-state":
                ReceiveAbilityState(parts);
                return true;
            case "construction":
                if (parts.Length == 6 && SkirmishOrders.Integer(parts[3], out var piece)
                    && replicas.TryGetValue(piece, out var structure)
                    && SkirmishOrders.Integer(parts[4], out var phase) && ReplicatedConstructionState((ConstructionState)phase)
                    && SkirmishOrders.Counter(parts[5], out var remaining))
                {
                    try
                    {
                        ApplyConstruction(piece, structure, (ConstructionState)phase, remaining);
                        if (structure.Buildable == null || structure.Buildable.GetMyConstructionState() != (ConstructionState)phase)
                            SkirmishSync.FailSnapshotRow($"construction state did not apply for {piece}");
                    }
                    catch (Exception error)
                    {
                        SkirmishSync.FailSnapshotRow($"construction state for {piece}: {error.Message}");
                        log.LogWarning($"Co-op guest construction failed for host id={piece}: {error.Message}");
                    }
                }
                else
                    SkirmishSync.FailSnapshotRow("invalid construction state");
                return true;
            case "remove":
                ReceiveRemovals(parts);
                return true;
            case "fx":
                if (parts.Length >= 7 && SkirmishOrders.Counter(parts[^1], out var effectStamp))
                    CombatEffects.QueueEffect(parts[..^1], effectStamp);
                return true;
            default:
                return false;
        }
    }

    internal static void AcknowledgeRemovals(string[] parts)
    {
        if (guest || match == null)
            return;
        var count = 0;
        for (var i = 3; i < parts.Length; ++i)
            if (SkirmishOrders.Integer(parts[i], out var id) && pendingRemovals.Remove(id))
                ++count;
        if (count > 0)
            log.LogInfo($"Co-op host received confirmation of {count} removals. {pendingRemovals.Count} waiting.");
    }

    private static void Spawn(int id, string typeName, int factionId, int rotation, float facing, Vector3 position, float health,
        bool initial, int fog, bool improved)
    {
        if (removals.Contains(id) || replicas.ContainsKey(id)
            || GameHooks.World is not { } world || GameHooks.Level is not { } level)
            return;
        var unit = rotation == -1;
        WorldEntity entity = null;
        if (initial)
            reservedStock.Remove(id, out entity);
        var reused = entity != null;
        if (entity == null)
        {
            if (!factions.TryGetValue(factionId, out var faction))
            {
                foreach (var item in world._factionCollection.factionNameToFaction.Values)
                {
                    if (item == null || item.id != factionId)
                        continue;
                    faction = item;
                    factions[factionId] = item;
                    break;
                }
            }
            var type = level._serializationManager.GetEntityTypeByName(typeName);
            if (type == null || faction == null || position.x < 0 || position.z < 0
                || position.x >= level.GetLevelWidth() || position.z >= level.GetLevelDepth()
                || (type.TryCast<UnitEntityType>() != null) != unit)
            {
                log.LogWarning($"Co-op guest could not resolve {typeName} id={id} faction={factionId} at {position}.");
                return;
            }
            if (unit)
                entity = world.SpawnUnitEntity(type, position, Quaternion.Euler(0f, facing, 0f), faction, null);
            else
            {
                PresentingConstruction = true;
                try
                {
                    var prepare = improved
                        ? applyImprovedReplica ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<WorldEntity>>(
                            (Action<WorldEntity>)ApplyImprovedReplica)
                        : null;
                    entity = world.SpawnDiscreteEntity(type, position, (Rotation)rotation, faction, false, prepare);
                }
                finally
                {
                    PresentingConstruction = false;
                }
            }
        }
        else if (improved)
            ApplyImprovedReplica(entity);
        if (entity == null)
        {
            log.LogWarning($"Co-op guest native spawn failed for {typeName} id={id}.");
            return;
        }
        if (!unit && (entity.Cast<DiscreteEntity>().GetDiscreteRotation() != (Rotation)rotation
            || GameHooks.IsImprovedPiece(entity) != improved))
            SkirmishSync.FailSnapshotRow($"piece rotation or improvement did not apply for {id}");
        if (unit)
        {
            entity.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, facing, 0f));
            bindingMovedUnit = true;
        }
        var replica = new Replica(entity, unit, id);
        replicas.Add(id, replica);
        claimed.Add(entity.Pointer, id);
        SkirmishFog.ApplyEnemyFog(replica.Fog, fog);
        if (unit && entity.GetEntityMind()?.TryCast<EnemyEntityMind>() is { } mind)
        {
            mind.StopBehaviour();
            if (entity.Cast<UnitEntity>().GetNavAgent() is { } agent && agent != null)
            {
                agent.enableRotation = false;
                agent.LockAgentMovement();
                HorrorVisuals.Track(id, entity, agent, guest: true);
            }
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest made enemy passive host id={id}.");
        }
        replica.Animation?.TraceRegistration();
        if (replica.Robustness == null)
            ApplyHealth(id, replica, health);
        if (GameHooks.TraceGameplay && unit)
            log.LogInfo($"Co-op guest unit binding host id={id} local id={entity.GetUniqueID()} expected={position} root={entity.transform.position} reused={reused}");
        if (!initial)
        {
            log.LogInfo($"Co-op guest spawned {typeName} host id={id}, local id={entity.GetUniqueID()}.");
            if (GameHooks.TraceGameplay && entity.TryCast<DiscreteEntity>() is { } structure)
                log.LogInfo($"Co-op guest structure host id={id} type={typeName} rotation={structure.GetDiscreteRotation()} position={structure.transform.position} improved={GameHooks.IsImprovedPiece(structure)}");
        }

    }

    private static void ApplyImprovedReplica(WorldEntity entity)
    {
        try
        {
            if (!GameHooks.ApplyPieceImprovement(entity))
                log.LogWarning($"Co-op guest could not apply the Master variant to {entity?.GetEntityType()?.name}.");
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest could not apply the Master variant: {error.Message}");
        }
    }

    private static void ApplyMotion(string[] parts, int tick, long stamp, long ticks)
    {
        for (var i = MotionHeader; i < parts.Length; i += MotionRow)
        {
            if (!SkirmishOrders.Integer(parts[i], out var id) || !replicas.TryGetValue(id, out var item)
                || !item.Unit || item.Entity == null || tick <= item.Sequence
                || !SkirmishOrders.TryPosition(parts, out var position, i + 1)
                || !SkirmishOrders.Scalar(parts[i + 4], out var facing)
                || !SkirmishOrders.Scalar(parts[i + 5], out var health) || health < 0)
                continue;
            item.Sequence = tick;
            QueueMotion(item, new MotionPose(stamp, position, Quaternion.Euler(0f, facing, 0f), health));
            if (TryAnimation(parts, i + 6, stamp, ticks, false, out var sample))
                item.Animation.Queue(sample);
        }
    }

    private static bool TryAnimation(string[] parts, int start, long stamp, long ticks, bool transition, out AnimationSample sample)
    {
        sample = default;
        if (!SkirmishOrders.Integer(parts[start], out var instance) || instance <= 0
            || !SkirmishOrders.Integer(parts[start + 1], out var kind) || kind is not (0 or UnitAnimation.Baked or UnitAnimation.Mecanim)
            || !SkirmishOrders.Integer(parts[start + 2], out var clip)
            || !SkirmishOrders.Scalar(parts[start + 3], out var phase) || phase is < 0f or > 1000000f
            || !SkirmishOrders.Scalar(parts[start + 4], out var rate) || rate is < 0f or > 64f
            || parts[start + 5] is not ("0" or "1"))
            return false;
        sample = new AnimationSample(stamp, ticks, instance, kind, clip, phase, rate, parts[start + 5] == "1", transition);
        return true;
    }

    private static void ApplyHealth(int id, Replica replica, float health, bool feedback = false, bool refresh = false)
    {
        var entity = replica.Entity;
        if (entity == null)
            return;
        var previous = entity.GetCurrentHealth();
        if (!refresh && MathF.Abs(previous - health) < 0.01f)
            return;
        try
        {
            var previousAuthority = authorizedMutation;
            authorizedMutation = (entity.Pointer, ReplicaMutation.Health);
            try
            {
                entity.SetCurrentHealth(health);
            }
            finally
            {
                authorizedMutation = previousAuthority;
            }
            if (GameHooks.TraceGameplay && !replica.Unit)
                log.LogInfo(FormattableString.Invariant($"Co-op guest structure health time={Timestamp} host id={id} before={previous:R} after={entity.GetCurrentHealth():R} expected={health:R}."));
            if (GameHooks.TraceGameplay && replica.Unit && entity.IsHorrorEntity()
                && replicas.Values.Any(owner => owner.Guide?.Target == id))
                log.LogInfo(FormattableString.Invariant($"Co-op guest targeted horror health id={id} before={previous:R} after={entity.GetCurrentHealth():R} expected={health:R}."));
            if (feedback && health > 0f && health < previous && entity.AreVisualsEnabled())
                CombatEffects.PlayEntitySound(entity, entity.TryCast<UnitEntity>() != null
                    ? EntityAction.UnitTakeDamage : EntityAction.PieceTakeDamage, entity.transform.position);
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest health update for host id={id}: {error.Message}");
        }
    }

    private static bool ApplyRemoval(int id, CombatEffects.DeathPose death)
    {
        if (removals.Contains(id))
            return true;
        if (reservedStock.TryGetValue(id, out var stock))
        {
            if (!DiscardStockEntity(stock))
                return false;
            reservedStock.Remove(id);
        }
        if (replicas.TryGetValue(id, out var item) && item.Entity != null)
        {
            var pointer = item.Entity.Pointer;
            var type = item.Entity.GetEntityType()?.name;
            var dismissed = item.Unit && death.Kind == CombatEffects.DeathKind.Dismissal;
            var visual = CombatEffects.CreateDeathVisual(id, item.Entity, item.Animation, death);
            var previousAuthority = authorizedMutation;
            authorizedMutation = (pointer, ReplicaMutation.Removal);
            try
            {
                item.Entity.DestroyWorldEntity();
                // A native renderer error can return through the trampoline before destruction is queued.
                if (dismissed && item.Entity != null && !item.Entity.CheckWillBeDestroyed())
                    UnityEngine.Object.Destroy(item.Entity.gameObject);
            }
            catch (Exception error)
            {
                CombatEffects.Discard(visual);
                log.LogWarning($"Co-op guest could not remove {type} host id={id}: {error.Message}");
                return false;
            }
            finally
            {
                authorizedMutation = previousAuthority;
            }
            CombatEffects.ShowDeathVisual(id, type, visual);
            claimed.Remove(pointer);
            log.LogInfo($"Co-op guest removed {type} host id={id}{(dismissed ? " reason=dismissed" : "")}.");
        }
        if (replicas.Remove(id, out var removed))
        {
            assembling.Remove(id);
            pendingWorkerAssignments.Remove(id);
            SkirmishFog.ForgetEnemy(removed.Fog);
            removed.Animation?.Release();
            removed.Guide?.Dispose();
            HorrorVisuals.Untrack(id);
        }
        removals.Add(id);
        return true;
    }

    internal static void Present()
    {
        if (!guest || match == null || !presentation.Ready)
            return;
        var moved = bindingMovedUnit;
        bindingMovedUnit = false;
        var now = Timestamp;
        var (stamp, ticks) = presentation.Advance(now);
        PresentWorkVisuals(now, stamp, ticks);
        foreach (var (id, replica) in replicas)
        {
            if (!replica.Unit || replica.Entity == null)
                continue;
            MotionPose? contact = null;
            while (replica.Motion.Count > 0 && replica.Motion.Values[0].Stamp <= stamp)
            {
                var due = replica.Motion.Values[0];
                replica.Motion.RemoveAt(0);
                replica.Shown = due;
                if (due.Health is { } health)
                    ApplyHealth(id, replica, health, feedback: true);
                if (due.ContactTarget >= 0)
                    contact = due;
            }
            replica.Animation.Present(now, stamp, ticks);
            if (replica.Shown is { } from)
            {
                HorrorVisuals.Present(id);
                var transform = replica.Entity.transform;
                var position = from.Position;
                var facing = from.Facing;
                if (replica.Motion.Count > 0)
                {
                    var next = replica.Motion.Values[0];
                    var fraction = (float)(stamp - from.Stamp) / (next.Stamp - from.Stamp);
                    position = Vector3.Lerp(from.Position, next.Position, fraction);
                    facing = Quaternion.Slerp(from.Facing, next.Facing, fraction);
                }
                if (transform.rotation != facing || transform.position != position)
                {
                    transform.SetPositionAndRotation(position, facing);
                    moved = true;
                }
                if (Time.realtimeSinceStartup < stopTraceUntil && from.Stamp != replica.LastStopTraceStamp
                    && replica.Entity.IsPlayerEntity())
                {
                    replica.LastStopTraceStamp = from.Stamp;
                    LogStopPosition("guest", id, from.Stamp, transform.position);
                }
                if (replica.GridArrival is { } arrival && from.Stamp >= arrival.Stamp)
                {
                    replica.GridArrival = null;
                    var settled = transform.position;
                    log.LogInfo(FormattableString.Invariant($"Co-op guest grid move {arrival.Order} unit={id} snapshot={from.Stamp} position=({settled.x:F3},{settled.y:F3},{settled.z:F3})."));
                }
                if (contact is { } used && HorrorVisuals.TraceContact(id, used.ContactTarget, used.Stamp))
                    log.LogInfo(FormattableString.Invariant($"Co-op guest structure contact stamp={used.Stamp} attacker={id} target={used.ContactTarget} expectedRoot={used.Position} rootPosition={transform.position} rootError={(transform.position - used.Position).magnitude:F3} lateMs={stamp - used.Stamp}."));
            }
        }
        foreach (var (id, replica) in replicas)
        {
            replica.Guide?.Present(replica.Entity);
            if (replica.PendingDeployment != null)
                PresentDeployment(id, replica, stamp);
            if (replica.Abilities is { Count: > 0 })
                PresentAbilityStates(id, replica, stamp);
        }
        // The paused guest still needs the colliders moved for native selection.
        if (moved)
            Physics.SyncTransforms();
        PresentStructureUpdates(stamp);
        CombatEffects.Present(Time.realtimeSinceStartup, stamp, ticks);
        presentedSnapshotStamp = stamp;
    }

    private static void LogStopPosition(string role, int id, long stamp, Vector3 position) =>
        log.LogInfo(FormattableString.Invariant(
            $"Co-op {role} stop position unit={id} snapshot={stamp} position=({position.x:F2},{position.y:F2},{position.z:F2})."));
}
