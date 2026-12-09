using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static readonly HashSet<int> pendingRecycleCancellations = new();

    private static bool AllowNativeRecycle(AutomaticBuildableComponent __instance) =>
        !SkirmishSync.IsGuestPlaying || !SkirmishWorld.IsReplica(__instance._myDiscreteEntity);

    private static bool CanRecycle(AutomaticBuildableComponent buildable, ConstructionState state) =>
        state is ConstructionState.Planned or ConstructionState.Assembling or ConstructionState.Built
        && !buildable.IsProtectedBuildable() && buildable.CanBeRecycled();

    private static bool CaptureRecycle(AutomaticBuildableComponent __0)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        if (CanOrder && __0 != null && SkirmishWorld.TryGetPlayerStructureId(__0._myDiscreteEntity, out var id)
            && CanRecycle(__0, __0.GetMyConstructionState()))
            SendRequest("recycle", FormattableString.Invariant($" {id}"));
        else
            connection?.SetStatus("Choose an eligible shared structure to recycle.");
        return false;
    }

    private static bool ExecuteRecycle(int number, int id)
    {
        try
        {
            if (pendingRecycleCancellations.Contains(id)
                || !SkirmishWorld.TryGetHostPlayerStructure(id, out var structure, out var buildable)
                || buildable._constructionManager is not { } manager || manager == null
                || manager.constructionInputHandler is not { } input || input == null)
                return false;

            var before = buildable.GetMyConstructionState();
            if (!CanRecycle(buildable, before)
                || !input.IsValidEntityToRecycle(structure, false, out var eligible, out _)
                || eligible == null || eligible.Pointer != buildable.Pointer)
                return false;

            // Cancelling an unfinished piece can leave it registered until native deletion runs.
            if (before is ConstructionState.Planned or ConstructionState.Assembling)
                pendingRecycleCancellations.Add(id);
            manager.DeplanizePlannedPiece(buildable);
            if (before == ConstructionState.Built && SkirmishWorld.TryGetHostPlayerStructure(id, out _, out var current)
                && current.GetMyConstructionState() == before)
                return false;
            log.LogInfo($"Co-op host started recycling structure id={id} state={before} for guest order {number}.");
            return true;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest recycle {number} for structure {id} failed: {error.Message}");
            return false;
        }
    }

    internal static void RetireRecycleCancellation(int id) => pendingRecycleCancellations.Remove(id);
}
