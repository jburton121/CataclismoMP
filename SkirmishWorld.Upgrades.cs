using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private static readonly HashSet<(string Type, bool Improved)> auditedUpgradeProducers = new();

    internal static void InvalidateProductionCatalogs()
    {
        foreach (var item in tracked.Values)
            item.ProductionRecipes = null;
        foreach (var replica in replicas.Values)
            replica.ProductionRecipes = null;
    }

    private static bool SendImprovementState(int id, HostEntity item)
    {
        if (item.Improvement == null || item.PublishedImproved || !item.Improvement.IsImproved())
            return true;
        if (!connection.Send(FormattableString.Invariant($"match improved {match} {id}")))
            return false;
        item.PublishedImproved = true;
        item.ProductionRecipes = null;
        log.LogInfo($"Co-op host improved existing structure id={id} type={item.Entity.GetEntityType()?.name}.");
        return true;
    }

    private static void ReceiveImprovementState(string[] parts)
    {
        if (parts.Length != 4 || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || replica.Unit || replica.Entity == null
            || GameHooks.IsImprovedPiece(replica.Entity))
            return;
        ApplyImprovedReplica(replica.Entity);
        replica.ProductionRecipes = null;
        if (GameHooks.IsImprovedPiece(replica.Entity))
            log.LogInfo($"Co-op guest improved existing structure host id={id} type={replica.Entity.GetEntityType()?.name}.");
        else
            SkirmishSync.FailSnapshotRow($"improvement did not apply for {id}");
    }

    private static void AuditProducerUpgrades(HostEntity item)
    {
        var type = item.Entity.GetEntityType()?.name;
        if (string.IsNullOrEmpty(type) || !auditedUpgradeProducers.Add((type, item.PublishedImproved)))
            return;
        var catalog = item.Producer.GetProductableRecipes();
        if (catalog == null)
            return;
        foreach (var key in catalog)
        {
            var recipe = key != null ? item.Producer.GetProductionRecipe(key) : null;
            if (recipe != null && (recipe.TryCast<TechnologyRecipe>() != null || recipe.TryCast<ImproveRecipe>() != null))
                log.LogInfo($"Co-op upgrade producer map={SkirmishSync.MapKey} type={type} improved={item.PublishedImproved} recipe={key.name}.");
        }
    }
}
