using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct WorkerAssignment(int Extra, int Limit);
    private static readonly Dictionary<int, WorkerAssignment> pendingWorkerAssignments = new();

    private static void SendWorkerAssignment(int id, HostEntity item)
    {
        var gatherer = item.Gatherer;
        if (gatherer == null || !gatherer.IsComponentInitialized())
            return;
        if (item.Buildable == null || item.Buildable.GetMyConstructionState() != ConstructionState.Built)
        {
            item.PublishedWorkers = null;
            return;
        }
        var workers = new WorkerAssignment(gatherer._currentExtraPawns, gatherer.GetMaxExtraPawns());
        if (workers != item.PublishedWorkers && connection.Send(FormattableString.Invariant(
            $"match worker-assignment {match} {id} {workers.Extra} {workers.Limit}")))
            item.PublishedWorkers = workers;
    }

    private static void ReceiveWorkerAssignment(string[] parts)
    {
        if (parts.Length == 6 && SkirmishOrders.Integer(parts[3], out var id)
            && replicas.TryGetValue(id, out var replica) && replica.Gatherer != null
            && SkirmishOrders.Integer(parts[4], out var extra) && extra >= 0
            && SkirmishOrders.Integer(parts[5], out var limit) && limit >= 0)
            pendingWorkerAssignments[id] = new WorkerAssignment(extra, limit);
    }

    internal static void PresentWorkerAssignments()
    {
        if (pendingWorkerAssignments.Count == 0)
            return;
        foreach (var (id, workers) in pendingWorkerAssignments.ToArray())
        {
            if (!replicas.TryGetValue(id, out var replica) || replica.Gatherer == null)
            {
                pendingWorkerAssignments.Remove(id);
                continue;
            }
            var gatherer = replica.Gatherer;
            if (!gatherer.IsComponentInitialized() || replica.Buildable == null
                || replica.Buildable.GetMyConstructionState() != ConstructionState.Built)
                continue;
            pendingWorkerAssignments.Remove(id);
            var delta = workers.Extra - gatherer._currentExtraPawns;
            if (delta == 0 && workers.Limit == gatherer.GetMaxExtraPawns())
                continue;
            gatherer._currentExtraPawns = workers.Extra;
            gatherer._currentMaxExtraPawns = workers.Limit;
            try
            {
                // Refresh the selected-building panels without allocating simulated pawns.
                if (delta != 0)
                    gatherer.UpdateEstimatedResourcesPerMin();
                gatherer.OnExtraPawnsAmountModified?.Invoke(gatherer, delta);
                log.LogInfo($"Co-op guest worker assignment building={id} extra={workers.Extra} limit={workers.Limit} total={gatherer.GetCurrentPawns()}.");
            }
            catch (Exception error)
            {
                log.LogWarning($"Co-op guest could not refresh worker assignment for building={id}: {error.Message}");
            }
        }
    }
}
