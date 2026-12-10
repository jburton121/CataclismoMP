using System.Globalization;
using DigitalSun.Castle;
using DigitalSun.Castle.UI;
using UnityEngine;
using AvailabilityList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.AvailabilityCondition>;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private const string MistfuelKey = "Fuel";
    private static readonly HashSet<string> cheatBuildings = new(StringComparer.Ordinal);
    private static readonly HashSet<string> cheatRecipes = new(StringComparer.Ordinal);
    private static readonly HashSet<IntPtr> cheatRanks = new();
    private static readonly Queue<string> pendingUnlocks = new();
    private static readonly HashSet<string> grantedUnlocks = new(StringComparer.Ordinal);
    private static readonly Dictionary<IntPtr, (PieceSelectionSlot Slot, int Glory)> changedCheatSlots = new();
    private static Action pendingCheat;
    private static CapResourceType mistfuelType;
    private static int cheatAmountControl;
    private static bool cheatsOpen, refreshCheatBuildings, refreshCheatRecipes, guestCheatRanks;
    private static bool applyingCheatProsperity;
    private static string cheatResource, cheatAmount = "100", cheatFeedback = "";

    internal static bool CanUseHostCheats =>
        match != null && !guest && connection is { IsHost: true } && !HostMatchEnded && GameHooks.Level != null;

    private static ImprovementAvailabilityTree CheatTree =>
        Object.FindFirstObjectByType<ImprovementAvailabilityManager>()?.currentImprovementAvailabilityTree;

    private static Rect CheatRect => Screen.width >= 903
        ? new Rect(511, 128, 368, 270)
        : new Rect(24, 258, 368, 270);

    internal static void ToggleHostCheats()
    {
        cheatsOpen = !cheatsOpen;
        if (!cheatsOpen)
            ClearCheatAmountFocus();
    }

    private static void ClearCheatAmountFocus()
    {
        if (cheatAmountControl != 0 && GUIUtility.keyboardControl == cheatAmountControl)
            GUIUtility.keyboardControl = 0;
        cheatAmountControl = 0;
    }

    internal static void DrawHostCheats()
    {
        if (!CanUseHostCheats || !cheatsOpen)
            return;
        var area = CheatRect;
        var mouseDown = Event.current.type == EventType.MouseDown;
        if (mouseDown && !area.Contains(Event.current.mousePosition))
            ClearCheatAmountFocus();
        GUILayout.BeginArea(area, GUI.skin.box);
        var enabled = GUI.enabled;
        try
        {
            GUI.enabled = enabled && pendingCheat == null;
            GUILayout.Label("Shared stockpile");
            var economy = GameHooks.Economy;
            var types = economy?.GetAllAvailableConsumableResourceTypes();
            var resources = new List<ResourceType>();
            if (types != null)
                foreach (var resource in types)
                    if (resource != null)
                        resources.Add(resource);
            if (economy != null && GetMistfuel(economy) is { } fuel && fuel != null)
                resources.Add(fuel);
            var selected = resources.FindIndex(resource => resource.name == cheatResource);
            if (resources.Count > 0)
            {
                selected = Math.Max(0, selected);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("<"))
                    selected = (selected + resources.Count - 1) % resources.Count;
                GUILayout.Label(resources[selected].name == MistfuelKey ? "Mistfuel" : resources[selected].name);
                if (GUILayout.Button(">"))
                    selected = (selected + 1) % resources.Count;
                GUILayout.EndHorizontal();
                cheatResource = resources[selected].name;

                GUILayout.BeginHorizontal();
                var focus = GUIUtility.keyboardControl;
                cheatAmount = GUILayout.TextField(cheatAmount, 10);
                if (mouseDown && GUIUtility.keyboardControl != focus)
                    cheatAmountControl = GUIUtility.keyboardControl;
                if (GUILayout.Button("Add resources"))
                {
                    var resourceName = cheatResource;
                    var amount = cheatAmount;
                    pendingCheat ??= () => GrantResources(resourceName, amount);
                }
                GUILayout.EndHorizontal();
            }
            else
                GUILayout.Label("The shared stockpile is loading.");

            GUILayout.Label("Unlock categories");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Buildings"))
                pendingCheat ??= GrantBuildings;
            if (GUILayout.Button("Units"))
                pendingCheat ??= GrantRecipes;
            if (GUILayout.Button("Abilities"))
                pendingCheat ??= GrantAbilityRanks;
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Unlock next Prosperity level"))
                pendingCheat ??= GrantProsperity;
            if (cheatFeedback.Length > 0)
                GUILayout.Label(cheatFeedback);
        }
        finally
        {
            GUI.enabled = enabled;
            GUILayout.EndArea();
            if (cheatAmountControl != GUIUtility.keyboardControl)
                cheatAmountControl = 0;
        }
    }

    private static bool AllowGameplayInputOutsideCoopHud()
    {
        var cheats = CanUseHostCheats;
        var guestHud = connection is { CanResyncGuest: true } or { CanOfferGuestDiagnostics: true };
        if (!cheats && !guestHud)
            return true;
        var position = Input.mousePosition;
        var pointer = new Vector2(position.x, Screen.height - position.y);
        return !connection.InGameStatusArea.Contains(pointer)
            && (!cheats || !cheatsOpen || (cheatAmountControl == 0 && !CheatRect.Contains(pointer)));
    }

    private static void TickHostCheats()
    {
        var command = pendingCheat;
        pendingCheat = null;
        try
        {
            if (CanUseHostCheats)
                command?.Invoke();
            if (!guest && SkirmishSync.HostCanPublish && !SkirmishSync.HostResynchronizing)
                PublishCheatUnlocks();
            RefreshCheatMenus();
        }
        catch (Exception error)
        {
            cheatFeedback = "The cheat action could not finish. Check the log.";
            log.LogWarning($"Co-op cheat update failed: {error.Message}");
        }
    }

    private static void GrantResources(string name, string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            cheatFeedback = "Enter a positive whole amount.";
            return;
        }
        var economy = GameHooks.Economy;
        if (economy == null)
            return;
        if (name == MistfuelKey && GetMistfuel(economy) is { } fuel && fuel != null)
        {
            var before = economy.GetResourceAvailableAmount(fuel);
            var capacity = economy.GetResourceCap(fuel);
            if ((double)capacity + amount > int.MaxValue || capacity + (float)amount <= capacity
                || !economy.ModifyCappedResourceCapacityPermanently(fuel, amount))
            {
                cheatFeedback = "This amount of Mistfuel could not be added.";
                return;
            }
            var after = economy.GetResourceAvailableAmount(fuel);
            cheatFeedback = $"Added {after - before:0.##} Mistfuel. Available {after:0.##}.";
            log.LogInfo(FormattableString.Invariant($"Co-op host cheat resources Mistfuel before={before:R} after={after:R} capacity={economy.GetResourceCap(fuel):R}."));
            return;
        }
        foreach (var type in economy.GetAllAvailableConsumableResourceTypes())
        {
            if (type == null || type.name != name)
                continue;
            var before = economy.GetResourceAvailableAmount(type);
            var balance = before + (float)amount;
            if (!float.IsFinite(balance) || balance <= before)
            {
                cheatFeedback = "This amount cannot be added to the current balance.";
                return;
            }
            economy.SetConsumableResources(type, balance, true);
            var after = economy.GetResourceAvailableAmount(type);
            cheatFeedback = $"Added {after - before:0.##} {name}. Shared total {after:0.##}.";
            log.LogInfo(FormattableString.Invariant($"Co-op host cheat resources {name} before={before:R} after={after:R}."));
            return;
        }
        cheatFeedback = "Choose a resource from the shared stockpile.";
    }

    private static CapResourceType GetMistfuel(EconomyManager economy)
    {
        if (mistfuelType != null)
            return mistfuelType;
        economy.TryGetResourceTypeByName(MistfuelKey, out var resource);
        if (resource == null)
            resource = GameHooks.Level?._serializationManager?.GetResourceTypeByName(MistfuelKey);
        mistfuelType = resource?.TryCast<CapResourceType>();
        return mistfuelType;
    }

    private static void ApplyHostCapacity(EconomyManager economy, CapResourceType type, float capacity, float reserved)
    {
        var oldCapacity = economy.GetResourceCap(type);
        var before = economy.GetResourceAvailableAmount(type);
        var capacityDelta = (double)capacity - oldCapacity;
        var reserveDelta = reserved - (oldCapacity - before);
        if (capacityDelta == 0d && reserveDelta == 0f)
            return;
        if (capacityDelta < int.MinValue || capacityDelta > int.MaxValue || capacityDelta != (int)capacityDelta
            || reserveDelta < int.MinValue || (double)reserveDelta > int.MaxValue)
            return;
        if (capacityDelta != 0d && !economy.ModifyResourceCapacity(type, (int)capacityDelta))
            return;
        if (reserveDelta != 0f)
            economy.SpendCapResources(type, reserveDelta);
        GameHooks.HostResourceUpdated();
        if (GameHooks.TraceGameplay)
            log.LogInfo(FormattableString.Invariant($"Co-op guest cap {type.name} {before:R} -> {economy.GetResourceAvailableAmount(type):R} capacity={economy.GetResourceCap(type):R}."));
    }

    private static void GrantProsperity()
    {
        var glory = Object.FindFirstObjectByType<GloryLevelController>();
        if (glory == null || !glory.IsInitialized || !glory.IsValidScenarioForGlory())
        {
            cheatFeedback = "Prosperity is unavailable on this map.";
            return;
        }
        var before = glory.GetCurrentGloryLevel();
        if (before >= glory.GetMaxGloryLevel())
        {
            cheatFeedback = $"Prosperity is already at level {before}.";
            return;
        }
        if (glory.IsResearching)
        {
            cheatFeedback = "Finish the current Prosperity research first.";
            return;
        }
        var next = glory.GetNextGloryLevel();
        if (next == null || next.LevelValue != before + 1 || !UnlockCheatProsperity(glory, next.LevelValue))
        {
            cheatFeedback = "This Prosperity level could not be unlocked.";
            return;
        }
        var after = glory.GetCurrentGloryLevel();
        refreshCheatRecipes = true;
        cheatFeedback = $"Unlocked Prosperity level {after}.";
        TraceCheatProsperity(glory, before, after);
    }

    private static void ApplyProsperity(int target)
    {
        var glory = Object.FindFirstObjectByType<GloryLevelController>();
        if (glory == null || !glory.IsInitialized || !glory.IsValidScenarioForGlory() || target > glory.GetMaxGloryLevel())
            return;
        var before = glory.GetCurrentGloryLevel();
        for (var level = before + 1; level <= target; level++)
        {
            if (!UnlockCheatProsperity(glory, level))
                break;
            TraceCheatProsperity(glory, level - 1, level);
        }
        refreshCheatRecipes |= glory.GetCurrentGloryLevel() > before;
    }

    private static bool AllowProsperityAchievement() => !applyingCheatProsperity;

    private static bool UnlockCheatProsperity(GloryLevelController glory, int tier)
    {
        applyingCheatProsperity = true;
        try
        {
            return glory.TryUnlockProsperityLevel(tier, true);
        }
        finally
        {
            applyingCheatProsperity = false;
        }
    }

    private static void TraceCheatProsperity(GloryLevelController glory, int before, int after)
    {
        var tier = glory.GetGloryLevel(after);
        var reward = tier?.Reward;
        var tech = reward == null ? "none" : $"{reward.name} researched={glory._technologyManager?.IsResearched(reward)}";
        var economy = GameHooks.Economy;
        var militaryCap = economy != null && economy.TryGetResourceTypeByName("Military", out var military) && military != null
            ? economy.GetResourceCap(military).ToString("R", CultureInfo.InvariantCulture) : "unknown";
        log.LogInfo($"Co-op {(guest ? "guest" : "host cheat")} Prosperity {before} -> {after}. Reward={tech}, military cap={militaryCap}.");
    }

    private static bool IsStandardCheatSlot(PieceSelectionSlot slot) =>
        slot != null && !slot.isHistorySlot && !slot._IsImprovedPiece && !slot.IsInventoryPiece();

    private static Dictionary<string, RecipeType> CheatRecipeCatalog(ImprovementAvailabilityTree tree)
    {
        var catalog = new Dictionary<string, RecipeType>(StringComparer.Ordinal);
        var manager = Object.FindFirstObjectByType<RecipesManager>();
        if (manager == null)
            return catalog;
        foreach (var recipe in manager.GetAllProductionRecipes())
        {
            if (recipe?.TryCast<EntityRecipe>()?.entityType?.TryCast<UnitEntityType>() == null
                || recipe.recipeType is not { } type || type == null
                || !tree.ExistsNode(type) || !tree.IsFulfillableInCurrentScenario(type))
                continue;
            catalog.TryAdd(type.name, type);
        }
        return catalog;
    }

    private static void GrantBuildings()
    {
        var manager = Object.FindFirstObjectByType<ImprovementAvailabilityManager>();
        var tree = manager?.currentImprovementAvailabilityTree;
        if (tree == null)
        {
            cheatFeedback = "The building catalog is loading.";
            return;
        }
        var count = 0;
        foreach (var slot in Object.FindObjectsByType<PieceSelectionSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!IsStandardCheatSlot(slot) || slot.entityType is not { } type || type == null
                || type.TryCast<DiscreteEntityType>() == null || !tree.IsFulfillableInCurrentScenario(type))
                continue;
            var glory = slot._gloryLevelController;
            var lockedByGlory = slot._isRegularEconomyLevel && glory != null
                && slot._requiredGloryLevel > glory.GetCurrentGloryLevel();
            if ((lockedByGlory || GameHooks.Level.IsPieceForbidden(type, false) || !manager.IsAvailable(type, out _))
                && QueueCheatUnlock('b', type.name, cheatBuildings))
                count++;
        }
        refreshCheatBuildings |= count > 0;
        ReportUnlockCount("building", count);
    }

    private static void GrantRecipes()
    {
        var manager = Object.FindFirstObjectByType<ImprovementAvailabilityManager>();
        var tree = manager?.currentImprovementAvailabilityTree;
        if (tree == null)
        {
            cheatFeedback = "The unit catalog is loading.";
            return;
        }
        var count = 0;
        foreach (var (name, type) in CheatRecipeCatalog(tree))
        {
            if ((!manager.IsAvailable(type, out _) || !tree.IsCurrentlyVisible(type))
                && QueueCheatUnlock('r', name, cheatRecipes))
                count++;
        }
        refreshCheatRecipes |= count > 0;
        ReportUnlockCount("unit recipe", count);
    }

    private static bool QueueCheatUnlock(char category, string name, HashSet<string> unlocked)
    {
        var token = category + Uri.EscapeDataString(name);
        if (token.Length + match.Length + "match cheat-unlock  ".Length > 512 || !unlocked.Add(name))
            return false;
        RecordCheatUnlock(token);
        return true;
    }

    private static void RecordCheatUnlock(string token)
    {
        if (grantedUnlocks.Add(token))
            pendingUnlocks.Enqueue(token);
    }

    private static void PublishCheatUnlocks(int maxBatches = 4)
    {
        for (var batch = 0; pendingUnlocks.Count > 0 && batch < maxBatches; batch++)
        {
            var message = new System.Text.StringBuilder($"match cheat-unlock {match}");
            var count = 0;
            foreach (var token in pendingUnlocks)
            {
                if (message.Length + 1 + token.Length > connection.ControlPacketLimit)
                    break;
                message.Append(' ').Append(token);
                count++;
            }
            if (count == 0 || !connection.Send(message.ToString()))
                break;
            for (var i = 0; i < count; i++)
                pendingUnlocks.Dequeue();
        }
    }

    private static void ReceiveCheatUnlocks(string[] parts)
    {
        for (var i = 3; i < parts.Length; i++)
        {
            var token = parts[i];
            if (token == "a")
            {
                guestCheatRanks = true;
                continue;
            }
            if (token.Length <= 1 || token[0] is not ('b' or 'r'))
                continue;
            var name = Uri.UnescapeDataString(token[1..]);
            // The host already checked scenario eligibility. Slots can bind these names after loading.
            if (token[0] == 'b' && cheatBuildings.Add(name))
            {
                refreshCheatBuildings = true;
                log.LogInfo($"Co-op guest restored building unlock {name}.");
            }
            if (token[0] == 'r' && cheatRecipes.Add(name))
            {
                refreshCheatRecipes = true;
                log.LogInfo($"Co-op guest restored recruitment unlock {name}.");
            }
        }
    }

    private static void RefreshCheatMenus()
    {
        if (refreshCheatBuildings)
        {
            refreshCheatBuildings = false;
            GameHooks.Level?.TriggerOnPiecesUnlocked();
            foreach (var slot in Object.FindObjectsByType<PieceSelectionSlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                RefreshUnlockedCheatSlot(slot);
        }
        if (refreshCheatRecipes)
        {
            refreshCheatRecipes = false;
            foreach (var panel in Object.FindObjectsByType<SelectedEntityManagementPanel_Right_ProductionTechCapabilitiesSubsectionController>(FindObjectsSortMode.None))
                if (panel != null)
                    panel.Refresh();
        }
    }

    private static void RefreshUnlockedCheatSlot(PieceSelectionSlot __instance)
    {
        if (cheatBuildings.Count == 0 || !IsStandardCheatSlot(__instance)
            || __instance.entityType == null || !cheatBuildings.Contains(__instance.entityType.name))
            return;
        // The stock slot caches both locks for visibility and selection.
        changedCheatSlots.TryAdd(__instance.Pointer, (__instance, __instance._requiredGloryLevel));
        __instance._isForbidden = false;
        __instance._requiredGloryLevel = 0;
        __instance.RefreshVisibility();
        __instance.RefreshSlot();
    }

    private static void ReportUnlockCount(string category, int count)
    {
        cheatFeedback = count == 0 ? $"No new {category} unlocks." : $"Added {count} {category} unlocks.";
        log.LogInfo($"Co-op host cheat unlocked {count} {category} entries.");
    }

    private static bool AllowCheatBuilding(EntityType __0, ref AvailabilityList __1, ref bool __result) =>
        ApplyCheatAvailability(cheatBuildings.Count > 0 && __0 != null && cheatBuildings.Contains(__0.name), ref __1, ref __result);

    private static bool AllowCheatRecipe(RecipeType __0, ref AvailabilityList __1, ref bool __result) =>
        ApplyCheatAvailability(cheatRecipes.Count > 0 && __0 != null && cheatRecipes.Contains(__0.name), ref __1, ref __result);

    private static bool ApplyCheatAvailability(bool unlocked, ref AvailabilityList conditions, ref bool result)
    {
        if (!unlocked)
            return true;
        conditions = new AvailabilityList();
        result = true;
        return false;
    }

    private static bool ShowCheatRecipe(RecipeType __0, ref bool __result)
    {
        if (cheatRecipes.Count == 0 || __0 == null || !cheatRecipes.Contains(__0.name))
            return true;
        __result = true;
        return false;
    }

    private static bool AllowCheatPiece(LevelManager __instance, EntityType __0, bool __1, ref bool __result)
    {
        if (cheatBuildings.Count == 0 || __1 || __0 == null || __instance != GameHooks.Level || !cheatBuildings.Contains(__0.name))
            return true;
        __result = false;
        return false;
    }

    private static IEnumerable<SkillLogic> LivePlayerSkills() =>
        Object.FindObjectsByType<SkillLogic>(FindObjectsSortMode.None).Where(skill => skill != null
            && skill._myWorldEntity is { } entity && entity != null && entity.IsAlive() && entity.IsPlayerEntity()
            && SkirmishWorld.GetAbilityType(skill) != SkirmishWorld.Ability.None);

    private static bool IsEligibleRank(ImprovementAvailabilityTree tree, SkillLevelMasterData rank) =>
        rank != null && rank.skillLevelType != null && tree.ExistsNode(rank.skillLevelType)
        && tree.IsFulfillableInCurrentScenario(rank.skillLevelType);

    private static void GrantAbilityRanks()
    {
        var tree = CheatTree;
        if (tree == null)
        {
            cheatFeedback = "The ability catalog is loading.";
            return;
        }

        var live = LivePlayerSkills().ToArray();
        var count = 0;
        foreach (var master in Resources.FindObjectsOfTypeAll<SkillMasterData>())
        {
            if (master == null || master.skillLevelMasterDataCollection is not { } variants || variants == null)
                continue;
            var existing = live.Where(skill => skill.skillMasterData == master && skill.IsSkillUnlocked()
                && skill._currentSkillType != null).Select(skill => skill._currentSkillType.Pointer).ToHashSet();
            foreach (var (type, ranks) in variants)
            {
                if (type == null || ranks == null || (existing.Count > 0 && !existing.Contains(type.Pointer)))
                    continue;
                var eligible = false;
                foreach (var rank in ranks)
                {
                    if (!IsEligibleRank(tree, rank))
                        continue;
                    eligible = true;
                    if (!tree.IsCurrentlyAvailable(rank.skillLevelType, out _) && cheatRanks.Add(rank.Pointer))
                        count++;
                }
                if (eligible && existing.Count == 0)
                    break;
            }
        }
        if (count > 0)
        {
            RecordCheatUnlock("a");
            foreach (var skill in live)
                RestoreCheatRank(skill, skill.IsSkillUnlocked() ? skill._currentSkillType : null);
        }
        ReportUnlockCount("ability rank", count);
    }

    private static void RememberCheatBranch(SkillLogic __instance, out SkillType __state) =>
        __state = cheatRanks.Count > 0 && __instance.IsSkillUnlocked() ? __instance._currentSkillType : null;

    private static void RestoreCheatRank(SkillLogic __instance, SkillType __state)
    {
        if (cheatRanks.Count == 0 || guest || match == null || __instance._myWorldEntity is not { } entity
            || entity == null || !entity.IsAlive() || !entity.IsPlayerEntity()
            || SkirmishWorld.GetAbilityType(__instance) == SkirmishWorld.Ability.None
            || __instance.skillMasterData?.skillLevelMasterDataCollection is not { } variants || variants == null)
            return;

        var current = __instance._currentSkillType;
        var retained = __state != null ? __state : __instance.IsSkillUnlocked() ? current : null;
        foreach (var (type, ranks) in variants)
        {
            if (type == null || ranks == null || (retained != null && type != retained))
                continue;
            for (var i = ranks.Count - 1; i >= 0; i--)
            {
                var rank = ranks[i];
                if (rank == null || !cheatRanks.Contains(rank.Pointer))
                    continue;
                if (current != type || __instance._currentSkillLevel < i)
                {
                    __instance._currentSkillType = type;
                    __instance._currentSkillLevel = i;
                    __instance._currentSkillLevelMasterData = rank;
                    __instance.OnCurrentSkillLevelChanged();
                }
                return;
            }
        }
    }

    private static void ClearHostCheats()
    {
        var restoreSkills = cheatRanks.Count > 0 || guestCheatRanks;
        refreshCheatBuildings = cheatBuildings.Count > 0;
        refreshCheatRecipes = cheatRecipes.Count > 0;
        cheatBuildings.Clear();
        cheatRecipes.Clear();
        cheatRanks.Clear();
        pendingUnlocks.Clear();
        grantedUnlocks.Clear();
        pendingCheat = null;
        mistfuelType = null;
        cheatsOpen = guestCheatRanks = false;
        cheatAmountControl = 0;
        cheatAmount = "100";
        cheatResource = null;
        cheatFeedback = "";
        try
        {
            if (GameHooks.Level != null)
            {
                foreach (var (slot, glory) in changedCheatSlots.Values)
                {
                    if (slot == null || slot.entityType == null)
                        continue;
                    slot._requiredGloryLevel = glory;
                    slot._isForbidden = GameHooks.Level.IsPieceForbidden(slot.entityType, false);
                    slot.RefreshVisibility();
                    slot.RefreshSlot();
                }
                if (restoreSkills)
                    foreach (var skill in LivePlayerSkills())
                        skill.RefreshCurrentSkillLevel();
                RefreshCheatMenus();
            }
        }
        catch (Exception error)
        {
            log?.LogWarning($"Co-op cheat reset could not refresh the old level: {error.Message}");
        }
        finally
        {
            changedCheatSlots.Clear();
            refreshCheatBuildings = refreshCheatRecipes = false;
        }
    }
}
