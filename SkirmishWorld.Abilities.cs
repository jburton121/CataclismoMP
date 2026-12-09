using DigitalSun.Castle;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    internal enum Ability { None, Shield, IrisImpact, IrisSummon, CoreImpact, CoreTeleport, Automatic }

    internal readonly record struct AbilityState(int Level, float TotalSeconds, long ReadyAt, bool Available, string Variant);

    private sealed class AbilityBinding(SkillLogic skill)
    {
        internal readonly SkillLogic Skill = skill;
        internal AbilityState? State;
        internal (long Stamp, AbilityState Sample)? Pending;
    }

    private static readonly Dictionary<Ability, AbilityBinding> noAbilities = new();

    internal static bool NeedsAbilityTarget(Ability ability) =>
        ability is Ability.Shield or Ability.IrisImpact or Ability.CoreTeleport;

    private static Dictionary<Ability, AbilityBinding> GetAbilities(WorldEntity entity, bool unit)
    {
        SkillsHandlerComponent handler = unit
            ? entity.SafeGetAutonomousComponent<UnitSkillsHandlerComponent>()
            : entity.SafeGetAutonomousComponent<SkillsHandlerComponent>();
        if (handler == null || !handler.IsComponentInitialized() || handler.GetAllSkillLogic() is not { } skills)
            return noAbilities;

        Dictionary<Ability, AbilityBinding> abilities = null;
        foreach (var skill in skills)
        {
            if (skill == null)
                continue;
            var ability = GetAbilityType(skill);
            if (ability != Ability.None)
                (abilities ??= new()).TryAdd(ability, new AbilityBinding(skill));
        }
        return abilities ?? noAbilities;
    }

    internal static Ability GetAbilityType(SkillLogic skill)
    {
        if (skill.TryCast<TheGirlShieldSkillLogic>() != null) return Ability.Shield;
        if (skill.TryCast<TheGirlImpactSkillLogic>() != null) return Ability.IrisImpact;
        if (skill.TryCast<TheGirlSummonSkillLogic>() != null) return Ability.IrisSummon;
        if (skill.TryCast<CoreImpactsSkillLogic>() != null) return Ability.CoreImpact;
        if (skill.TryCast<CoreTeleportSkillLogic>() != null) return Ability.CoreTeleport;
        return skill.TryCast<AutomaticSkillLogic>() != null ? Ability.Automatic : Ability.None;
    }

    internal static SkillLogic FindHostAbility(int id, Ability ability)
    {
        if (!tracked.TryGetValue(id, out var item) || item.Entity == null || !item.Entity.IsAlive()
            || !item.Entity.IsPlayerEntity() || item.Entity.CheckWillBeDestroyed())
            return null;
        var abilities = item.Abilities ??= GetAbilities(item.Entity, item.Unit);
        return abilities.TryGetValue(ability, out var binding) ? binding.Skill : null;
    }

    internal static bool TryGetGuestAbility(SkillLogic skill, out int id, out Ability ability, out AbilityState? state)
    {
        id = -1;
        ability = Ability.None;
        state = null;
        var entity = skill._myWorldEntity;
        if (entity == null || !claimed.TryGetValue(entity.Pointer, out id) || !replicas.TryGetValue(id, out var replica)
            || !entity.IsPlayerEntity())
            return false;
        var abilities = replica.Abilities ??= GetAbilities(entity, replica.Unit);
        foreach (var (key, binding) in abilities)
        {
            if (binding.Skill == null || binding.Skill.Pointer != skill.Pointer)
                continue;
            ability = key;
            state = binding.State;
            return true;
        }
        return false;
    }

    internal static float AbilityRemainingSeconds(AbilityState state) =>
        (float)(Math.Max(0, state.ReadyAt - presentation.CurrentTicks) / (double)TimeSpan.TicksPerSecond);

    private static bool ValidAbilityCooldown(float seconds) => seconds is >= 0f and <= 3600f;

    private static void SendAbilityStates(int id, HostEntity item, long stamp, long ticks)
    {
        var abilities = item.Abilities ??= GetAbilities(item.Entity, item.Unit);
        foreach (var (ability, binding) in abilities)
        {
            var skill = binding.Skill;
            if (skill == null)
                continue;
            var level = skill.GetCurrentSkillLevel();
            var seconds = level < 0 ? 0f : skill.GetSkillCooldown();
            if (!ValidAbilityCooldown(seconds))
                continue;
            var duration = TimeSpan.FromSeconds(seconds).Ticks;
            var readyAt = duration == 0 || skill._lastUsedTime <= ticks - duration
                ? 0 : Math.Max(0, skill._lastUsedTime + duration);
            var available = level >= 0 && (ability == Ability.Automatic ? skill.IsValidEntityState() : skill.CanUseSkill());
            var variant = skill._currentSkillType?.name ?? "";
            var state = new AbilityState(level, seconds, readyAt, available, variant);
            if (binding.State == state)
                continue;
            var message = FormattableString.Invariant(
                $"match ability-state {match} {id} {(int)ability} {level} {seconds:R} {readyAt} {(available ? 1 : 0)} {stamp} v{Uri.EscapeDataString(variant)}");
            if (connection.Send(message))
            {
                binding.State = state;
                if (GameHooks.TraceGameplay)
                    log.LogInfo($"Co-op host ability state {ability} entity={id} level={level} readyAt={readyAt} available={available} stamp={stamp}.");
            }
        }
    }

    private static void ReceiveAbilityState(string[] parts)
    {
        if (parts.Length != 11 || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || replica.Entity == null || !replica.Entity.IsPlayerEntity()
            || !SkirmishOrders.Integer(parts[4], out var key) || key is < (int)Ability.Shield or > (int)Ability.Automatic
            || !SkirmishOrders.Integer(parts[5], out var level) || level is < -1 or > 32
            || !SkirmishOrders.Scalar(parts[6], out var seconds) || !ValidAbilityCooldown(seconds)
            || !SkirmishOrders.Counter(parts[7], out var readyAt) || parts[8] is not ("0" or "1")
            || !SkirmishOrders.Counter(parts[9], out var stamp) || parts[10].Length is < 1 or > 240 || parts[10][0] != 'v')
            return;
        var abilities = replica.Abilities ??= GetAbilities(replica.Entity, replica.Unit);
        if (abilities.TryGetValue((Ability)key, out var binding))
            binding.Pending = (stamp, new AbilityState(level, seconds, readyAt, parts[8] == "1", Uri.UnescapeDataString(parts[10][1..])));
    }

    private static void PresentAbilityStates(int id, Replica replica, long stamp)
    {
        foreach (var (ability, binding) in replica.Abilities)
        {
            if (binding.Pending is not { } pending || pending.Stamp > stamp)
                continue;
            binding.Pending = null;
            var skill = binding.Skill;
            if (skill == null)
                continue;
            var state = pending.Sample;
            var variant = skill._currentSkillType;
            if (!string.IsNullOrEmpty(state.Variant) && variant?.name != state.Variant)
            {
                var catalog = skill.skillMasterData?.skillLevelMasterDataCollection;
                if (catalog != null)
                    foreach (var candidate in catalog.Keys)
                        if (candidate != null && candidate.name == state.Variant)
                        {
                            variant = candidate;
                            break;
                        }
            }
            if (skill._currentSkillLevel != state.Level || variant != skill._currentSkillType)
            {
                skill._currentSkillType = variant;
                skill._currentSkillLevel = state.Level;
                skill.RefreshParameters();
            }
            binding.State = state;
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest ability state {ability} entity={id} level={state.Level} remaining={AbilityRemainingSeconds(state):F2} available={state.Available}.");
        }
    }
}
