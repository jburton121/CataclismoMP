using DigitalSun.Castle;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool CaptureDismiss(UnitEntity __instance)
    {
        if (!SkirmishSync.IsGuestPlaying)
        {
            if (SkirmishWorld.PublishingAnimation && __instance.IsAlive() && !__instance.CheckWillBeDestroyed())
                SkirmishWorld.MarkDismissal(__instance);
            return true;
        }

        if (CanOrder && SkirmishWorld.TryGetPlayerUnit(__instance, out var id) && !__instance.CheckWillBeDestroyed())
            SendRequest("dismiss", FormattableString.Invariant($" {id}"));
        return false;
    }

    private static void ReceiveDismiss(string[] parts)
    {
        if (parts.Length != 5 || !Integer(parts[4], out var id) || id < 0
            || !AcceptRequest(parts[3], out var number))
            return;

        var accepted = false;
        try
        {
            var unit = SkirmishWorld.FindHostPlayerUnit(id)?.TryCast<UnitEntity>();
            if (unit != null && !unit.CheckWillBeDestroyed() && HasDismissCapability(unit))
            {
                unit.Dismiss();
                accepted = unit == null || !unit.IsAlive() || unit.CheckWillBeDestroyed();
                if (accepted)
                    log.LogInfo($"Co-op host dispatched guest dismiss {number} for unit {id}.");
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host dismiss {number} for unit {id} failed: {error.Message}");
        }
        Record(number, accepted);
    }

    private static bool HasDismissCapability(UnitEntity unit)
    {
        var manager = Object.FindFirstObjectByType<CapabilityManager>();
        var capabilities = unit.GetCapabilityTypes();
        if (manager == null || capabilities == null)
            return false;
        var forbidden = Object.FindFirstObjectByType<TechnologyManager>()?.GetForbiddenCapabilityTypes();
        foreach (var type in capabilities)
            if (type != null && forbidden?.Contains(type) != true
                && manager.GetCapabilityLogic(type)?.TryCast<DieCapabilityLogic>() != null)
                return true;
        return false;
    }
}
