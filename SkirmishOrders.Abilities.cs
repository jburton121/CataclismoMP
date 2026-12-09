using DigitalSun.Castle;
using UnityEngine;
using Ability = CataclismoMP.SkirmishWorld.Ability;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static (IntPtr Skill, Vector3Int Tile) abilityTarget;
    private static readonly HashSet<IntPtr> guestTeleports = new();
    private static bool applyingGuestTeleport;

    private static bool CaptureAbility(SkillLogic __instance, ref bool __result)
    {
        __result = false;
        if (!SkirmishSync.IsGuestPlaying)
        {
            // The stock Confirm assumes the button was available when aiming began.
            if (!SkirmishWorld.PublishingAnimation)
                return true;
            if (!__instance.CanUseSkill())
                return false;
            if (abilityTarget.Skill != __instance.Pointer)
                guestTeleports.Remove(__instance.Pointer);
            return true;
        }
        if (!CanOrder || !SkirmishWorld.TryGetGuestAbility(__instance, out var id, out var ability, out _)
            || !__instance.CanUseSkill())
            return false;

        var args = FormattableString.Invariant($" {id} {(int)ability}");
        if (SkirmishWorld.NeedsAbilityTarget(ability))
        {
            var aimed = __instance.Cast<DirectTwoStepsSkillLogic>();
            if (!aimed.TryGetTargetedVoxelAndCollider(out var tile, out _)
                || !aimed.IsValidTargetPosition(new Vector3(tile.x, tile.y, tile.z)))
                return false;
            args += FormattableString.Invariant($" {tile.x} {tile.y} {tile.z}");
        }
        __result = SendRequest("ability", args);
        return false;
    }

    private static bool UseAbilityTarget(DirectTwoStepsSkillLogic __instance, ref Vector3Int __0,
        ref Collider __1, ref bool __result)
    {
        if (abilityTarget.Skill == IntPtr.Zero || __instance.Pointer != abilityTarget.Skill)
            return true;
        // These stock confirmations use the voxel and leave the collider unused.
        __0 = abilityTarget.Tile;
        __1 = null;
        __result = true;
        return false;
    }

    private static void ReceiveAbilityOrder(string[] parts)
    {
        if (parts.Length is not (6 or 9) || !Integer(parts[4], out var id) || id < 0
            || !Integer(parts[5], out var key) || key < (int)Ability.Shield || key > (int)Ability.CoreTeleport)
            return;
        var ability = (Ability)key;
        var targeted = SkirmishWorld.NeedsAbilityTarget(ability);
        if (parts.Length != (targeted ? 9 : 6))
            return;
        Vector3Int tile = default;
        if (targeted)
        {
            if (!Integer(parts[6], out var x) || !Integer(parts[7], out var y) || !Integer(parts[8], out var z))
                return;
            tile = new Vector3Int(x, y, z);
        }
        if (!AcceptRequest(parts[3], out var number))
            return;

        var accepted = false;
        try
        {
            var skill = SkirmishWorld.FindHostAbility(id, ability);
            var level = GameHooks.Level;
            if (skill != null && skill.CanUseSkill() && (!targeted || (level != null
                && level.IsTileInPlayableArea(tile.x, tile.z) && level._voxelWorldManager != null
                && !level._voxelWorldManager.OutOfBounds(tile))))
            {
                var previous = abilityTarget;
                if (targeted)
                    abilityTarget = (skill.Pointer, tile);
                var markedTeleport = ability == Ability.CoreTeleport && guestTeleports.Add(skill.Pointer);
                try
                {
                    accepted = skill.Confirm();
                }
                finally
                {
                    abilityTarget = previous;
                    if (markedTeleport && !accepted)
                        guestTeleports.Remove(skill.Pointer);
                }
                if (accepted)
                    log.LogInfo($"Co-op host accepted guest ability {number} {ability} entity={id} tile={tile}.");
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host ability {number} {ability} entity={id} failed: {error.Message}");
        }
        Record(number, accepted);
    }

    private static bool BeginTeleportApplication(CoreTeleportSkillLogic._ApplyTeleport_d__24 __instance,
        out (bool Previous, IntPtr Caster) __state)
    {
        var caster = __instance.__4__this;
        var pointer = caster == null ? IntPtr.Zero : caster.Pointer;
        __state = (applyingGuestTeleport, pointer);
        applyingGuestTeleport = guestTeleports.Contains(pointer);
        return HostCombatOnly();
    }

    private static Exception EndTeleportApplication((bool Previous, IntPtr Caster) __state, bool __result, Exception __exception)
    {
        if (!__result || __exception != null)
            guestTeleports.Remove(__state.Caster);
        applyingGuestTeleport = __state.Previous;
        return __exception;
    }

    // Applying a guest teleport also reaches the host's stock deploy cursor and input mode.
    private static bool AllowTeleportUi() => !applyingGuestTeleport;

    private static bool UseHostAbilityAvailability(SkillLogic __instance, ref bool __result)
    {
        if (!SkirmishSync.IsGuestPlaying || !SkirmishWorld.TryGetGuestAbility(__instance, out _, out var ability, out var state))
            return true;
        __result = ability != Ability.Automatic && state is { Available: true } && __instance._myWorldEntity.IsAlive();
        return false;
    }

    private static bool UseHostAutomaticSkillState(SkillLogic __instance, ref bool __result)
    {
        if (!SkirmishSync.IsGuestPlaying || !SkirmishWorld.TryGetGuestAbility(__instance, out _, out var ability, out var state)
            || ability != Ability.Automatic)
            return true;
        __result = state is { Available: true };
        return false;
    }

    private static bool UseHostAbilityCooldown(SkillLogic __instance, ref float __result)
    {
        if (!SkirmishSync.IsGuestPlaying || !SkirmishWorld.TryGetGuestAbility(__instance, out _, out _, out var state))
            return true;
        __result = state is { } sample ? SkirmishWorld.AbilityRemainingSeconds(sample) : 0f;
        return false;
    }

    private static bool UseHostAbilityTotalCooldown(SkillLogic __instance, ref float __result)
    {
        if (!SkirmishSync.IsGuestPlaying || !SkirmishWorld.TryGetGuestAbility(__instance, out _, out _, out var state))
            return true;
        __result = state?.TotalSeconds ?? 0f;
        return false;
    }
}
