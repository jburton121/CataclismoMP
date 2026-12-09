using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct GridOrder(int Order, Vector3Int Tile, Vector3 Center, bool Interrupted = false);

    internal static void TrackGridMove(WorldEntity unit, int order, Vector3Int tile, Vector3 center)
    {
        if (tracked.TryGetValue(unit.GetUniqueID(), out var item))
        {
            item.GridMove = new GridOrder(order, tile, center);
            item.AttackGuideTarget = -1;
        }
    }

    internal static bool HasGridMove(WorldEntity unit) =>
        unit != null && tracked.TryGetValue(unit.GetUniqueID(), out var item) && item.GridMove.HasValue;

    internal static void ClearGridMove(WorldEntity unit)
    {
        if (unit != null && tracked.TryGetValue(unit.GetUniqueID(), out var item))
            item.GridMove = null;
    }

    internal static void CompleteGridMove(WorldEntity unit, bool interrupted)
    {
        if (unit == null || !tracked.TryGetValue(unit.GetUniqueID(), out var item) || item.GridMove is not { Interrupted: false } move)
            return;
        item.GridMove = interrupted ? move with { Interrupted = true } : null;
        var status = interrupted ? "interrupted" : "arrived";
        var stamp = Timestamp;
        var id = unit.GetUniqueID();
        if (interrupted || GameHooks.TraceGameplay)
            connection.Send(FormattableString.Invariant($"match grid-result {match} {move.Order} {id} {status} {stamp}"));
        if (GameHooks.TraceGameplay)
        {
            var position = unit.transform.position;
            log.LogInfo(FormattableString.Invariant($"Co-op host grid move {move.Order} {status} unit={id} tile={move.Tile} snapshot={stamp} position=({position.x:F3},{position.y:F3},{position.z:F3})."));
        }
    }

    internal static void TraceGridArrival(int id, int order, long stamp)
    {
        if (GameHooks.TraceGameplay && replicas.TryGetValue(id, out var replica) && replica.Unit)
            replica.GridArrival = (order, stamp);
    }
}
