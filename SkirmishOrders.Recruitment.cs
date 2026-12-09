using System.Globalization;
using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool AllowNativeProduction() => !SkirmishSync.IsGuestMatch;

    private static bool CaptureProductionCancellation()
    {
        if (AllowNativeProduction())
            return true;
        if (CanOrder)
            connection.SetStatus("The host manages the production queue.");
        return false;
    }

    private static bool CaptureProduction(ProductionComponent __instance, RecipeType __0)
    {
        if (AllowNativeProduction())
            return true;
        if (CanOrder && __0 != null && __0.name is { Length: > 0 } key
            && SkirmishWorld.TryGetPlayerStructureId(__instance.GetWorldEntity()?.TryCast<DiscreteEntity>(), out var id)
            && __instance.GetProductionRecipe(__0) is { } recipe && recipe != null)
        {
            var verb = ProductionOrderKind(recipe);
            if (verb != null)
            {
                SendRequest(verb, FormattableString.Invariant($" {id} {Uri.EscapeDataString(key)}"));
                return false;
            }
            connection?.SetStatus("That production recipe is unavailable in co-op.");
        }
        else
            connection?.SetStatus("Choose an available recipe at a shared production building.");
        return false;
    }

    private static string ProductionOrderKind(ProductionRecipe recipe)
    {
        if (recipe.TryCast<EntityRecipe>()?.entityType?.TryCast<UnitEntityType>() != null)
            return "recruit";
        return recipe.TryCast<TechnologyRecipe>() != null || recipe.TryCast<ImproveRecipe>() != null ? "upgrade" : null;
    }

    private static bool ExecuteProduction(int number, int id, string key, string verb)
    {
        try
        {
            var production = FindUsableProducer(id);
            if (production == null || production.IsProductionQueueFull()
                || production._economyManager is not { } economy || economy == null
                || GameHooks.World is not { } world || world == null
                || UnityEngine.Object.FindFirstObjectByType<ImprovementAvailabilityManager>() is not { } availability
                || availability == null || production.GetProductableRecipes() is not { } availableRecipes)
                return false;

            RecipeType selected = null;
            foreach (var candidate in availableRecipes)
            {
                if (candidate == null || candidate.name != key)
                    continue;
                if (selected != null && selected.Pointer != candidate.Pointer)
                    return false;
                selected = candidate;
            }
            if (selected == null || !availability.IsAvailable(selected, out _)
                || production.GetProductionRecipe(selected) is not { } recipe || recipe == null
                || ProductionOrderKind(recipe) != verb
                || !recipe.IsAffordable(economy) || production.GetProductionQueue() is not { } queue)
                return false;
            // Stock Iris recruitment also checks whether any producer already has her queued.
            if (recipe.TryCast<IrisEntityRecipe>() != null && (!production.IsIrisProductionAvailable
                || production._recipesManager == null || production._recipesManager.IsIrisBeingProduced))
                return false;

            var producer = production.GetWorldEntity();
            var techManager = production._technologyManager;
            var tech = recipe.TryCast<TechnologyRecipe>()?.techType;
            var improvement = recipe.TryCast<ImproveRecipe>()?.improveEntityType;
            if (verb == "upgrade" && tech == null && improvement == null)
                return false;
            var improveComponent = improvement != null ? producer?.SafeGetAutonomousComponent<ImproveEntityComponent>() : null;
            if (tech != null && (techManager == null || techManager.IsResearched(tech) || techManager.IsResearching(tech)
                || !availability.IsAvailable(tech, out _)))
                return false;
            if (improvement != null && (improveComponent == null || improveComponent.GetImproveEntityType() != improvement
                || improveComponent.IsImproved() || improveComponent.IsImproving() || !availability.IsAvailable(improvement, out _)))
                return false;
            var faction = producer?.GetFaction();
            if (faction == null)
                return false;
            var queueBefore = queue.Count;
            var countBefore = verb == "recruit" ? world.GetEntitiesAmountPerFaction(faction) : 0;
            List<(ResourceType Resource, int Cost, float Before)> balances = null;
            if (GameHooks.TraceGameplay && recipe.GetResourcesCost() is { } costs)
            {
                balances = new();
                foreach (var cost in costs)
                    balances.Add((cost.Key, cost.Value, economy.GetResourceAvailableAmount(cost.Key)));
            }

            // The stock queue invokes the recipe's cost deduction as part of accepting it.
            production.AddProduction(selected);
            var queued = production.GetProductionQueue()?.Count > queueBefore;
            var spawned = verb == "recruit" && world.GetEntitiesAmountPerFaction(faction) > countBefore;
            var completed = tech != null && techManager.IsResearched(tech) || improveComponent != null && improveComponent.IsImproved();
            if (!queued && !spawned && !completed)
                return false;

            log.LogInfo($"Co-op host accepted guest {verb} {number} producer={id} type={recipe.TryCast<EntityRecipe>()?.entityType?.name ?? producer.GetEntityType()?.name} recipe={key} queued={queued} spawned={spawned} completed={completed}.");
            if (balances != null)
                foreach (var balance in balances)
                    log.LogInfo(string.Create(CultureInfo.InvariantCulture,
                        $"Co-op host {verb} cost order={number} resource={balance.Resource.name} recipe={balance.Cost} before={balance.Before:R} after={economy.GetResourceAvailableAmount(balance.Resource):R}."));
            return true;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest {verb} {number} at producer {id} failed: {error.Message}");
            return false;
        }
    }
}
