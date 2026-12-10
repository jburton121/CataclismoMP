using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    internal readonly record struct ContactPose(int Id, long Stamp, long Ticks, float Scale, Vector3 Position, float Facing);
    private readonly record struct StructureUpdate(int Id, float Health, bool Repairing, CombatEffects.DeathPose? Death,
        WallState? Wall = null);
    private static readonly PriorityQueue<StructureUpdate, (long Stamp, long Order)> structureUpdates = new();
    private static readonly HashSet<int> queuedStructureRemovals = new();
    private static long structureUpdateOrder;

    internal static ContactPose? CaptureContact(WorldEntity attacker)
    {
        if (!PublishingAnimation || attacker == null || attacker.IsPlayerEntity()
            || GameHooks.Level?._timeManager is not { } clock)
            return null;
        var id = attacker.GetUniqueID();
        if (!tracked.TryGetValue(id, out var item) || !item.Sent || !item.Unit)
            return null;
        var transform = attacker.transform;
        return new ContactPose(id, Timestamp, clock.GetScaledGameTimeTicks(), Time.timeScale, transform.position, transform.eulerAngles.y);
    }

    internal static void SendContact(ContactPose pose, int target)
    {
        var p = pose.Position;
        if (PublishingAnimation && connection.Send(FormattableString.Invariant(
            $"match contact {match} {pose.Id} {target} {pose.Stamp} {pose.Ticks} {pose.Scale:R} {p.x:F3} {p.y:F3} {p.z:F3} {pose.Facing:F2}"))
            && HorrorVisuals.TraceContact(pose.Id, target, pose.Stamp))
            log.LogInfo(FormattableString.Invariant($"Co-op host structure contact stamp={pose.Stamp} attacker={pose.Id} target={target} rootPosition={p}."));
    }

    private static void ReceiveContact(string[] parts)
    {
        if (parts.Length != 12 || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || !replica.Unit || replica.Entity == null
            || !SkirmishOrders.Integer(parts[4], out var target) || target < 0
            || !SkirmishOrders.Counter(parts[5], out var stamp) || !SkirmishOrders.Counter(parts[6], out var ticks)
            || !SkirmishOrders.Scalar(parts[7], out var scale) || scale is < 0f or > 16f
            || !SkirmishOrders.TryPosition(parts, out var position, 8)
            || !SkirmishOrders.Scalar(parts[11], out var facing) || facing is < -360f or > 360f)
            return;
        presentation.Observe(stamp, ticks, scale, Timestamp);
        if (!QueueMotion(replica, new MotionPose(stamp, position, Quaternion.Euler(0f, facing, 0f), null, target))
            && GameHooks.TraceGameplay)
            log.LogInfo($"Co-op guest skipped late structure contact stamp={stamp} attacker={id} target={target} shown={replica.Shown?.Stamp}.");
    }

    private static bool QueueMotion(Replica replica, MotionPose pose)
    {
        if (replica.Shown is { } shown && (pose.Stamp < shown.Stamp
            || (pose.Stamp == shown.Stamp && shown.ContactTarget >= 0 && pose.ContactTarget < 0)))
            return false;
        if (replica.Motion.TryGetValue(pose.Stamp, out var pending))
        {
            if (pose.ContactTarget < 0)
                pose = pending with { Health = pose.Health };
            else if (pose.Health == null)
                pose = pose with { Health = pending.Health };
        }
        replica.Motion[pose.Stamp] = pose;
        if (replica.Motion.Count > 16)
            replica.Motion.RemoveAt(0);
        return true;
    }

    private static void QueueStructureUpdate(long stamp, StructureUpdate update) =>
        structureUpdates.Enqueue(update, (stamp, ++structureUpdateOrder));

    private static void ReceiveRemovals(string[] parts)
    {
        List<int> acknowledged = null;
        for (var i = 3; i < parts.Length; ++i)
        {
            var row = parts[i];
            var separator = row.IndexOf(':');
            if (separator < 1 || !SkirmishOrders.Counter(row[..separator], out var stamp)
                || !CombatEffects.TryRemoval(row[(separator + 1)..], out var id, out var death))
                continue;
            if (replicas.TryGetValue(id, out var replica) && !replica.Unit)
            {
                if (queuedStructureRemovals.Add(id))
                    QueueStructureUpdate(stamp, new StructureUpdate(id, 0f, false, death));
            }
            else if (ApplyRemoval(id, death))
                (acknowledged ??= new()).Add(id);
        }
        ConfirmRemovals(acknowledged);
    }

    private static void PresentStructureUpdates(long stamp)
    {
        List<int> acknowledged = null;
        HashSet<int> refreshedWalls = null;
        var budget = SkirmishSync.GuestRejoining ? 64 : int.MaxValue;
        while (budget-- > 0 && structureUpdates.TryPeek(out var update, out var priority) && priority.Stamp <= stamp)
        {
            structureUpdates.Dequeue();
            if (update.Death is { } death)
            {
                queuedStructureRemovals.Remove(update.Id);
                if (ApplyRemoval(update.Id, death))
                    (acknowledged ??= new()).Add(update.Id);
            }
            else if (replicas.TryGetValue(update.Id, out var replica))
            {
                if (replica.Repairable != null && replica.Repairable.isRepairing != update.Repairing)
                {
                    replica.Repairable.isRepairing = update.Repairing;
                    if (GameHooks.TraceGameplay)
                        log.LogInfo($"Co-op guest repair host id={update.Id} active={update.Repairing} health={update.Health:R}");
                }
                if (update.Wall is { } wall)
                {
                    try
                    {
                        if (ApplyWallState(update.Id, replica, wall, priority.Stamp))
                            (refreshedWalls ??= new()).Add(update.Id);
                    }
                    catch (Exception error)
                    {
                        log.LogWarning($"Co-op guest wall state could not apply for {update.Id}: {error.Message}");
                    }
                }
                else
                    ApplyHealth(update.Id, replica, update.Health, feedback: true);
            }
        }
        if (refreshedWalls != null)
            foreach (var id in refreshedWalls)
            {
                if (!replicas.TryGetValue(id, out var replica) || replica.Entity == null || replica.Robustness == null)
                    continue;
                try
                {
                    replica.Robustness.OnPieceRobustnessTierChangeTriggered?.Invoke(replica.Robustness);
                    replica.WallVisualReady = true;
                }
                catch (Exception error)
                {
                    log.LogWarning($"Co-op guest wall visuals could not refresh for {id}: {error.Message}");
                }
            }
        ConfirmRemovals(acknowledged);
    }

    private static void ConfirmRemovals(List<int> acknowledged)
    {
        if (acknowledged == null)
            return;
        foreach (var ids in acknowledged.Chunk(32))
            connection.Send($"match removed {match} {string.Join(' ', ids)}");
    }
}
