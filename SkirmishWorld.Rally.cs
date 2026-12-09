using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct RallyMarker(Vector3 Point, int Target, string StaticType, Vector3 StaticPosition);
    private static readonly Dictionary<int, RallyMarker> pendingRallyMarkers = new();

    internal static bool TryGetReplicaId(WorldEntity entity, out int id)
    {
        id = -1;
        return entity != null && claimed.TryGetValue(entity.Pointer, out id);
    }

    internal static WorldEntity FindHostRallyTarget(int id) =>
        tracked.TryGetValue(id, out var item) && item.Sent && item.Entity != null && item.Entity.IsAlive() ? item.Entity : null;

    private static void SendRallyState(int id, HostEntity item)
    {
        var producer = item.Producer;
        if (producer == null || !producer.HasFlag() || producer.flagVisuals == null)
            return;
        var p = producer.flagVisuals.Position;
        var target = producer._spawnInteractables?.GetWorldEntity();
        var targetId = target != null && target.IsAlive() ? target.GetUniqueID() : -1;
        var message = FormattableString.Invariant($"match rally-state {match} {id} {p.x:R} {p.y:R} {p.z:R} {targetId}");
        if (targetId >= 0 && !tracked.ContainsKey(targetId) && target.TryCast<DiscreteEntity>() != null
            && target.GetEntityType()?.name is { Length: > 0 } name)
        {
            var location = target.transform.position;
            message += FormattableString.Invariant($" {Uri.EscapeDataString(name)} {location.x:R} {location.y:R} {location.z:R}");
        }
        if (item.PublishedRally != message && connection.Send(message))
            item.PublishedRally = message;
    }

    private static void ReceiveRallyState(string[] parts)
    {
        if (parts.Length is not (8 or 12) || !SkirmishOrders.Integer(parts[3], out var id)
            || !SkirmishOrders.TryPosition(parts, out var position, 4)
            || !SkirmishOrders.Integer(parts[7], out var target) || target < -1
            || !replicas.TryGetValue(id, out var replica) || replica.Producer == null)
            return;
        var staticPosition = default(Vector3);
        string staticType = null;
        if (parts.Length == 12)
        {
            if (target < 0 || parts[8].Length is < 1 or > 180 || !SkirmishOrders.TryPosition(parts, out staticPosition, 9))
                return;
            staticType = Uri.UnescapeDataString(parts[8]);
        }
        pendingRallyMarkers[id] = new RallyMarker(position, target, staticType, staticPosition);
    }

    internal static void PresentRallyMarkers()
    {
        if (!guest || pendingRallyMarkers.Count == 0)
            return;
        foreach (var (id, marker) in pendingRallyMarkers.ToArray())
        {
            if (!replicas.TryGetValue(id, out var replica) || replica.Entity == null || replica.Producer == null)
            {
                pendingRallyMarkers.Remove(id);
                continue;
            }
            var producer = replica.Producer;
            if (producer.flagVisuals == null || !producer.IsComponentInitialized())
                continue;
            pendingRallyMarkers.Remove(id);
            try
            {
                producer.flagVisuals.Position = marker.Point;
                var target = marker.StaticType != null
                    ? SkirmishOrders.FindStaticRallyTarget(marker.StaticType, marker.StaticPosition)
                    : marker.Target >= 0 ? FindReplica(marker.Target) : null;
                producer._spawnInteractables = target?.GetInteractablesHandler();
                if (replica.Entity.IsSelected())
                    producer.ComputePathVisuals();
                producer.RefreshGizmosVisuals();
                if (GameHooks.TraceGameplay)
                    log.LogInfo($"Co-op guest rally producer={id} flag={marker.Point} target={marker.Target}.");
            }
            catch (Exception error)
            {
                log.LogWarning($"Co-op guest rally presentation for {id} failed: {error.Message}");
            }
        }
    }
}
