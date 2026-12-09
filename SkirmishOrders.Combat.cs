using DigitalSun.Castle;
using static CataclismoMP.SkirmishWorld;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool reportedGuestMeleeTick;

    private static bool HostCombatOnly() => !SkirmishSync.IsGuestMatch;

    private static bool AllowMeleeTick(ref bool __result)
    {
        if (HostCombatOnly())
            return true;
        if (!reportedGuestMeleeTick)
        {
            reportedGuestMeleeTick = true;
            log.LogInfo("Co-op guest blocked the stock melee AI coroutine.");
        }
        __result = false;
        return false;
    }

    private static bool AllowReplicaDestruction(WorldEntity __instance) =>
        AllowReplicaMutation(__instance, ReplicaMutation.Removal);

    private static bool AllowReplicaHealthWrite(WorldEntity __instance) =>
        AllowReplicaMutation(__instance, ReplicaMutation.Health);

    private static bool AllowStressTransition(BaseStressPiece __instance) =>
        HostCombatOnly() || AllowReplicaMutation(__instance._myEntity, ReplicaMutation.Stress);

    private static bool BeginStructureHit(AttackableComponent __instance, AttackerComponent __0, AttackInfo __1,
        out (WorldEntity Target, int TargetId, int AttackerId, float Previous, ContactPose? Contact) __state)
    {
        __state = default;
        if (!HostCombatOnly())
        {
            if (GameHooks.TraceGameplay)
                AllowReplicaMutation(__instance.GetWorldEntity(), ReplicaMutation.Attack);
            return false;
        }
        if (!PublishingAnimation)
            return true;
        try
        {
            var target = __instance.GetWorldEntity();
            if (target != null && target.TryCast<DiscreteEntity>() != null && target.IsPlayerEntity())
            {
                var attacker = __1?.attackerEntity ?? __0?.GetWorldEntity();
                __state = (target, target.GetUniqueID(), attacker?.GetUniqueID() ?? -1, target.GetCurrentHealth(), CaptureContact(attacker));
            }
            else if (GameHooks.TraceGameplay && target != null && target.IsHorrorEntity()
                && (__1?.attackerEntity ?? __0?.GetWorldEntity()) is { } bowman && IsBowman(bowman))
                __state = (target, target.GetUniqueID(), bowman.GetUniqueID(), target.GetCurrentHealth(), null);
        }
        catch (Exception error)
        {
            log.LogDebug($"Co-op host could not trace structure hit: {error.Message}");
        }
        return true;
    }

    private static void EndStructureHit((WorldEntity Target, int TargetId, int AttackerId, float Previous, ContactPose? Contact) __state)
    {
        if (__state.Target is null)
            return;
        try
        {
            var after = __state.Target.GetCurrentHealth();
            if (__state.Contact is { } pose && after < __state.Previous)
                SendContact(pose, __state.TargetId);
            if (GameHooks.TraceGameplay)
            {
                var kind = __state.Target.IsHorrorEntity() ? "Bowman hit" : "structure hit";
                log.LogInfo(FormattableString.Invariant($"Co-op host {kind} time={Timestamp} attacker={__state.AttackerId} target={__state.TargetId} before={__state.Previous:R} after={after:R}."));
            }
        }
        catch (Exception error)
        {
            log.LogDebug($"Co-op host could not trace structure hit result for {__state.TargetId}: {error.Message}");
        }
    }
}
