using DigitalSun.Castle;
using DigitalSun.Castle.UI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static readonly Queue<string> completedTechnologies = new();
    private static readonly List<string> technologyHistory = new();
    private static readonly HashSet<string> observedTechnologies = new(StringComparer.Ordinal);
    private static readonly HashSet<string> publishedResearching = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> publishedCaps = new(StringComparer.Ordinal);
    private static readonly Queue<string[]> pendingGuestResearch = new();
    private static TechnologyManager upgradeTechnology;
    private static GloryLevelController upgradeGlory;
    private static bool seededTechnologies, auditedUpgrades;
    private static string publishedProsperity;
    private static float nextCapRefresh;
    private static bool waitingForGuestResearch;

    internal static bool GuestProgressionReady => pendingGuestResearch.Count == 0 && !refreshCheatBuildings && !refreshCheatRecipes;

    private static TechnologyManager UpgradeTechnology => upgradeTechnology != null
        ? upgradeTechnology : upgradeTechnology = Object.FindFirstObjectByType<TechnologyManager>();

    private static GloryLevelController UpgradeGlory => upgradeGlory != null
        ? upgradeGlory : upgradeGlory = Object.FindFirstObjectByType<GloryLevelController>();

    private static void ResetUpgradeSync()
    {
        completedTechnologies.Clear();
        technologyHistory.Clear();
        observedTechnologies.Clear();
        publishedResearching.Clear();
        publishedCaps.Clear();
        pendingGuestResearch.Clear();
        upgradeTechnology = null;
        upgradeGlory = null;
        seededTechnologies = auditedUpgrades = false;
        waitingForGuestResearch = false;
        publishedProsperity = null;
        nextCapRefresh = 0f;
    }

    private static void RecordHostTechnology(TechType __0, bool __result)
    {
        if (__result && SkirmishSync.IsActive && !SkirmishSync.IsGuestMatch)
            EnqueueTechnology(__0);
    }

    private static void EnqueueTechnology(TechType type)
    {
        if (type != null && type.name is { Length: > 0 } name && observedTechnologies.Add(name))
        {
            technologyHistory.Add(name);
            completedTechnologies.Enqueue(name);
        }
    }

    private static bool CaptureProsperityPurchase(GloryLevelController __instance)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        if (CanOrder && __instance.GetNextGloryLevel() is { } next && next != null)
            SendRequest("buy-prosperity", FormattableString.Invariant($" {next.LevelValue}"));
        return false;
    }

    private static bool ExecuteProsperityPurchase(int number, int tier)
    {
        try
        {
            var glory = UpgradeGlory;
            if (glory == null || !glory.IsInitialized || !glory.IsValidScenarioForGlory() || glory.IsResearching
                || glory.GetNextGloryLevel()?.LevelValue != tier || !glory.TryBuyNextGloryResearch())
                return false;
            log.LogInfo($"Co-op host bought Prosperity {tier} for guest order {number}.");
            return true;
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op Prosperity purchase {number} failed: {error.Message}");
            return false;
        }
    }

    private static bool PublishUpgradeState()
    {
        var manager = UpgradeTechnology;
        if (manager != null)
        {
            if (!seededTechnologies && manager.GetResearchedTechList() is { } initial)
            {
                foreach (var type in initial)
                    EnqueueTechnology(type);
                seededTechnologies = true;
            }
            while (completedTechnologies.TryPeek(out var completed))
            {
                if (!connection.Send($"match tech-done {match} {Uri.EscapeDataString(completed)}"))
                    return false;
                completedTechnologies.Dequeue();
                log.LogInfo($"Co-op host published technology {completed}.");
            }
            if (manager.GetResearchingTechList() is { } active)
            {
                var current = new HashSet<string>(StringComparer.Ordinal);
                foreach (var type in active)
                    if (type != null && type.name is { Length: > 0 } name)
                        current.Add(name);
                foreach (var name in publishedResearching.Where(name => !current.Contains(name)).ToArray())
                {
                    if (!connection.Send($"match researching {match} {Uri.EscapeDataString(name)} 0"))
                        return false;
                    publishedResearching.Remove(name);
                }
                foreach (var name in current)
                {
                    if (publishedResearching.Contains(name))
                        continue;
                    if (!connection.Send($"match researching {match} {Uri.EscapeDataString(name)} 1"))
                        return false;
                    publishedResearching.Add(name);
                }
            }
        }
        var glory = UpgradeGlory;
        if (glory != null && glory.IsInitialized && glory.IsValidScenarioForGlory())
        {
            var progress = glory.IsResearching ? Mathf.Clamp01(glory.NextLevelResearchProgress) : 0f;
            var message = FormattableString.Invariant($"match prosperity {match} {glory.GetCurrentGloryLevel()} {(glory.IsResearching ? 1 : 0)} {progress:F3}");
            if (message != publishedProsperity)
            {
                if (!connection.Send(message))
                    return false;
                publishedProsperity = message;
            }
        }
        return true;
    }

    private static void ReceiveUpgradeState(string[] parts)
    {
        if (parts[1] == "capacity")
        {
            try
            {
                ReceiveCapacity(parts);
            }
            catch (Exception error)
            {
                log.LogWarning($"Co-op upgrade state capacity failed: {error.Message}");
            }
            return;
        }
        pendingGuestResearch.Enqueue(parts);
        if (pendingGuestResearch.Count == 1)
            ApplyPendingGuestResearch();
    }

    private static void ApplyPendingGuestResearch()
    {
        while (pendingGuestResearch.TryPeek(out var parts))
        {
            if (!TryApplyGuestResearch(parts))
            {
                if (!waitingForGuestResearch)
                    log.LogInfo($"Co-op guest waiting to apply {parts[1]} {parts[3]}.");
                waitingForGuestResearch = true;
                return;
            }
            pendingGuestResearch.Dequeue();
            waitingForGuestResearch = false;
        }
    }

    private static bool TryApplyGuestResearch(string[] parts)
    {
        try
        {
            if (parts[1] == "prosperity")
            {
                if (parts.Length != 6 || !Integer(parts[3], out var level) || level <= 0 || parts[4] is not ("0" or "1")
                    || !Scalar(parts[5], out var progress) || progress is < 0f or > 1f)
                    return true;
                var glory = UpgradeGlory;
                if (glory == null || !glory.IsInitialized || !glory.IsValidScenarioForGlory() || level > glory.GetMaxGloryLevel())
                    return false;
                var wasResearching = glory.IsResearching;
                var isResearching = parts[4] == "1";
                if (level > glory.GetCurrentGloryLevel())
                {
                    glory._isResearching = false;
                    ApplyProsperity(level);
                    if (glory.GetCurrentGloryLevel() != level)
                    {
                        glory._isResearching = wasResearching;
                        return false;
                    }
                }
                glory._isResearching = isResearching;
                glory._nextLevelResearchProgress = progress;
                if (!wasResearching && isResearching)
                    glory.OnGloryResearchStarted?.Invoke();
                else if (wasResearching && !isResearching)
                    glory.OnGloryResearchFinished?.Invoke();
                return true;
            }
            var completed = parts[1] == "tech-done";
            if (parts.Length != (completed ? 4 : 5) || parts[3].Length is < 1 or > 256
                || (!completed && parts[4] is not ("0" or "1")))
                return true;
            var manager = UpgradeTechnology;
            var type = manager == null ? null : manager.techTypeCollection?.GetTechTypeByName(Uri.UnescapeDataString(parts[3]));
            if (type == null)
                return false;
            if (!completed && parts[4] == "1")
            {
                if (!manager.IsResearched(type) && !manager.IsResearching(type))
                {
                    manager.AddResearchingTech(type);
                    refreshCheatRecipes = true;
                }
                return true;
            }
            if (manager.IsResearching(type))
            {
                manager.RemoveResearchingTech(type);
                refreshCheatRecipes = true;
            }
            if (!completed || manager.IsResearched(type))
                return true;
            // This is the native completion callback. The purchase stays on the producer on the host.
            manager.ResearchTechnology(type, null);
            if (!manager.IsResearched(type))
                return false;
            refreshCheatBuildings = refreshCheatRecipes = true;
            SkirmishWorld.InvalidateProductionCatalogs();
            log.LogInfo($"Co-op guest applied technology {type.name}.");
            return true;
        }
        catch (Exception error)
        {
            if (!waitingForGuestResearch)
                log.LogWarning($"Co-op upgrade state {parts[1]} failed: {error.Message}");
            return false;
        }
    }

    private static bool PresentProsperityLockTag(PieceSelectionSlot __instance)
    {
        if (!SkirmishSync.IsActive)
            return true;
        var tag = __instance.prosperityLockedTag;
        if (tag == null)
            return false;

        // Avoid the stock pooled predicate, which dereferenced an invalid condition on this build.
        var conditions = __instance._unfulfilledUnlockConditionsList;
        if (!__instance._isForbidden && __instance._isRegularEconomyLevel && conditions != null
            && (cheatBuildings.Count == 0 || __instance._IsImprovedPiece
                || __instance.entityType == null || !cheatBuildings.Contains(__instance.entityType.name)))
        {
            for (var i = 0; i < conditions.Count; i++)
            {
                var entry = conditions[i];
                var condition = entry == null ? null : entry.TryCast<GloryLevelAvailabilityCondition>();
                if (condition == null)
                    continue;
                tag.Set(true, condition.requiredGloryLevel);
                return false;
            }
        }
        tag.gameObject.SetActive(false);
        return false;
    }

    private static void PublishCapacities()
    {
        var economy = GameHooks.Economy;
        if (economy == null)
            return;
        var refresh = Time.realtimeSinceStartup >= nextCapRefresh;
        if (refresh)
            nextCapRefresh = Time.realtimeSinceStartup + 2f;
        var fuel = GetMistfuel(economy);
        foreach (var type in economy.GetAllAvailableCapResourceTypes())
        {
            if (type == fuel)
                fuel = null;
            Publish(type);
        }
        if (fuel != null)
            Publish(fuel);

        void Publish(CapResourceType type)
        {
            if (type == null || string.IsNullOrEmpty(type.name))
                return;
            var capacity = economy.GetResourceCap(type);
            var reserved = capacity - economy.GetResourceAvailableAmount(type);
            var name = type.name;
            var message = FormattableString.Invariant($"match capacity {match} {Uri.EscapeDataString(name)} {capacity:R} {reserved:R}");
            if ((refresh || !publishedCaps.TryGetValue(name, out var last) || last != message) && connection.Send(message))
                publishedCaps[name] = message;
        }
    }

    private static void ReceiveCapacity(string[] parts)
    {
        if (parts.Length != 6 || parts[3].Length is < 1 or > 128
            || !Scalar(parts[4], out var capacity) || capacity < 0f
            || !Scalar(parts[5], out var reserved) || reserved < 0f
            || GameHooks.Economy is not { } economy || economy == null)
            return;
        var name = Uri.UnescapeDataString(parts[3]);
        foreach (var type in economy.GetAllAvailableCapResourceTypes())
        {
            if (type != null && type.name == name)
            {
                ApplyHostCapacity(economy, type, capacity, reserved);
                return;
            }
        }
        var fuel = GetMistfuel(economy);
        if (fuel != null && fuel.name == name)
            ApplyHostCapacity(economy, fuel, capacity, reserved);
    }

    private static void AuditUpgradeCatalog()
    {
        if (auditedUpgrades || !GameHooks.TraceGameplay)
            return;
        try
        {
            var tree = Object.FindFirstObjectByType<ImprovementAvailabilityManager>()?.currentImprovementAvailabilityTree;
            var recipes = Object.FindFirstObjectByType<RecipesManager>()?.GetAllProductionRecipes();
            var info = Object.FindFirstObjectByType<EntityInfoManager>();
            if (tree == null || recipes == null || recipes.Count == 0 || info == null)
                return;
            auditedUpgrades = true;
            var buildings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var seen = new HashSet<IntPtr>();
            foreach (var slot in Object.FindObjectsByType<PieceSelectionSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var type = slot?.entityType;
                if (type == null || !seen.Add(type.Pointer)
                    || !info.TryGetEntityComponentMasterData<ProductionComponentMasterData>(type, out var master) || master == null
                    || master.GetProductableRecipes() is not { } catalog)
                    continue;
                foreach (var key in catalog)
                {
                    if (key == null)
                        continue;
                    if (!buildings.TryGetValue(key.name, out var producers))
                        buildings[key.name] = producers = new HashSet<string>(StringComparer.Ordinal);
                    producers.Add(type.name);
                }
            }
            foreach (var recipe in recipes)
            {
                if (recipe == null || recipe.recipeType == null || ProductionOrderKind(recipe) != "upgrade")
                    continue;
                var key = recipe.recipeType;
                var recipeNode = tree.ExistsNode(key);
                var tech = recipe.TryCast<TechnologyRecipe>()?.techType;
                var improve = recipe.TryCast<ImproveRecipe>()?.improveEntityType;
                var techNode = tech != null && tree.ExistsNode(tech);
                var improveNode = improve != null && tree.ExistsNode(improve);
                if ((recipeNode && !tree.IsFulfillableInCurrentScenario(key))
                    || (techNode && !tree.IsFulfillableInCurrentScenario(tech))
                    || (improveNode && !tree.IsFulfillableInCurrentScenario(improve)))
                    continue;
                buildings.TryGetValue(key.name, out var producers);
                if (!recipeNode && !techNode && !improveNode && producers == null)
                    continue;
                var conditionNames = new HashSet<string>(StringComparer.Ordinal);
                if (recipeNode)
                    AddConditions(tree.GetConditions(key));
                if (techNode)
                    AddConditions(tree.GetConditions(tech));
                if (improveNode)
                    AddConditions(tree.GetConditions(improve));
                log.LogInfo($"Co-op upgrade inventory map={SkirmishSync.MapKey} recipe={key.name} result={tech?.name ?? improve?.name} catalogProducers={string.Join(",", producers ?? Enumerable.Empty<string>())} requirements={string.Join(",", conditionNames)}.");

                void AddConditions(Il2CppSystem.Collections.Generic.List<AvailabilityCondition> conditions)
                {
                    if (conditions != null)
                        foreach (var condition in conditions)
                            if (condition != null)
                                conditionNames.Add(condition.name);
                }
            }
        }
        catch (Exception error)
        {
            auditedUpgrades = true;
            log.LogWarning($"Co-op upgrade inventory unavailable: {error.Message}");
        }
    }
}
