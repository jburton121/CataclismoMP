using WorldEntityList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.WorldEntity>;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool CaptureStop(WorldEntityList __0)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        var sent = false;
        if (CanOrder && __0 != null)
        {
            foreach (var entity in __0)
            {
                if (!SkirmishWorld.TryGetPlayerUnit(entity, out var id))
                    continue;
                if (!SendRequest("stop", FormattableString.Invariant($" {id}")))
                    return false;
                if (!sent)
                    SkirmishWorld.TraceStopPositions();
                sent = true;
            }
        }
        if (!sent)
            connection?.SetStatus("Select a shared unit to stop.");
        return false;
    }

    private static bool ExecuteStop(int number, int id)
    {
        var unit = SkirmishWorld.FindHostPlayerUnit(id);
        if (unit == null || !GameHooks.TryStop(unit))
            return false;
        SkirmishWorld.TraceStopPositions();
        log.LogInfo($"Co-op host dispatched guest stop {number} for unit {id}.");
        return true;
    }
}
