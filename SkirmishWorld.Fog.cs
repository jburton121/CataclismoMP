using System.Text;
using DigitalSun.Castle;
using FoW;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private static double nextEnemyFog;

    private static FogOfWarEvents GetEnemyFog(WorldEntity entity, bool unit) =>
        unit && !entity.IsPlayerEntity() ? entity._fogOfWarEventsHandler?.fogOfWarEvents : null;

    private static int ReadFogValue(FogOfWarEvents fog) =>
        fog == null ? -1 : fog._initialized ? fog.currentFogValue : byte.MaxValue;

    private static int FogBand(FogOfWarEvents fog, int value) => value < 0 ? -1
        : (value < fog.minFogStrengthScaled ? 1 : 0) | (value < fog.minPartiallyVisibleFogStrengthScaled ? 2 : 0);

    internal static void SendEnemyFog(double now, bool force = false)
    {
        if (guest || match == null || (!force && now < nextEnemyFog))
            return;
        nextEnemyFog = now + 0.05d;
        var prefix = $"match enemy-fog {match}";
        StringBuilder message = null;
        List<(HostEntity Entity, int Band)> batch = null;
        foreach (var (id, item) in tracked)
        {
            if (!item.Sent || item.Fog == null)
                continue;
            var value = ReadFogValue(item.Fog);
            var band = FogBand(item.Fog, value);
            if (band == item.SentFogBand)
                continue;
            message ??= new StringBuilder(prefix);
            batch ??= new();
            var row = FormattableString.Invariant($" {id} {value}");
            if (message.Length + row.Length > BatchLimit)
            {
                if (!SendBatch())
                    return;
                message.Clear().Append(prefix);
                batch.Clear();
            }
            message.Append(row);
            batch.Add((item, band));
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op host enemy fog id={id} value={value} band={band}.");
        }
        if (batch is { Count: > 0 })
            SendBatch();

        bool SendBatch()
        {
            if (!connection.Send(message.ToString()))
                return false;
            foreach (var (entity, band) in batch)
                entity.SentFogBand = band;
            return true;
        }
    }

    private static void ReceiveEnemyFog(string[] parts)
    {
        if ((parts.Length - 3) % 2 != 0)
            return;
        for (var index = 3; index < parts.Length; index += 2)
        {
            if (!SkirmishOrders.Integer(parts[index], out var id) || !replicas.TryGetValue(id, out var replica)
                || replica.Fog == null || !SkirmishOrders.Integer(parts[index + 1], out var value) || value is < 0 or > 255)
                continue;
            SkirmishFog.ApplyEnemyFog(replica.Fog, value);
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest enemy fog id={id} value={value} visible={replica.Entity.IsVisible()}.");
        }
    }
}
