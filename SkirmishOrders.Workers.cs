using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool CaptureWorkerAssignment(SupplyChainPawnsCapabilityLogic __instance,
        SupplyChainResourceGathererComponent __0, ref bool __result)
    {
        if (AllowNativeProduction())
            return true;
        __result = false;
        if (CanOrder && __0 != null
            && SkirmishWorld.TryGetPlayerStructureId(__0.GetWorldEntity()?.TryCast<DiscreteEntity>(), out var id))
        {
            var action = __instance.TryCast<SupplyChainPawnsIncreaseCapabilityLogic>() != null ? "add" : "remove";
            SendRequest("workers", FormattableString.Invariant($" {id} {action}"));
        }
        return false;
    }

    private static bool ExecuteWorkerAssignment(int number, int id, bool increase)
    {
        try
        {
            if (!SkirmishWorld.TryGetHostPlayerStructure(id, out var entity, out var buildable)
                || buildable.GetMyConstructionState() != ConstructionState.Built
                || entity.SafeGetAutonomousComponent<SupplyChainResourceGathererComponent>() is not { } gatherer
                || gatherer == null || !gatherer.IsComponentInitialized())
                return false;

            var before = gatherer.GetCurrentPawns();
            var accepted = increase ? gatherer.TryIncreasePawns(false) : gatherer.TryDecreasePawns(false);
            log.LogInfo($"Co-op host worker order={number} building={id} action={(increase ? "add" : "remove")} accepted={accepted} workers={before}->{gatherer.GetCurrentPawns()}.");
            return accepted;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host worker order={number} building={id} failed: {error.Message}");
            return false;
        }
    }
}
