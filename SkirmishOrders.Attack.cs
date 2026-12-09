using DigitalSun.Castle;
using DigitalSun.Castle.FSMBehaviours;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;
using OrderResultList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.OrderResult>;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    internal static bool IsBowman(WorldEntity entity) => entity != null && entity.GetEntityType()?.name is
        "EntityType_RTS_Human_Ranged_Parabolic-01" or "EntityType_RTS_Human_Reinforcement_Ranged_Parabolic-01";

    private static bool CaptureRightClickAttack(SelectableList __0, InteractablesHandler __2, bool __3, bool __4,
        ref OrderResultList __result)
    {
        if (!SkirmishSync.IsGuestPlaying || __2?.GetWorldEntity() is not { } target || target == null || !target.IsHorrorEntity())
            return true;
        SendAttack(__0, target, __4 ? CommandType.Attack : CommandType.MoveAggressive, __3);
        __result = new OrderResultList();
        return false;
    }

    private static bool CaptureAttackCapability(SelectableList __0, InteractablesHandler __1, bool __2, CommandType __3,
        ref bool __result)
    {
        if (!SkirmishSync.IsGuestPlaying || !IsAttackCommand(__3)
            || __1?.GetWorldEntity() is not { } target || target == null || !target.IsHorrorEntity())
            return true;
        __result = SendAttack(__0, target, __3, __2);
        return false;
    }

    private static bool SendAttack(SelectableList selected, WorldEntity target, CommandType command, bool capability)
    {
        var unit = selected?.Count == 1 ? selected[0]?.TryCast<WorldEntity>() : null;
        if (CanOrder && IsBowman(unit) && SkirmishWorld.TryGetPlayerUnit(unit, out var actor)
            && SkirmishWorld.TryGetHorrorId(target, out var horror))
            return SendRequest("attack", FormattableString.Invariant($" {actor} {horror} {(int)command} {(capability ? 1 : 0)}"));
        connection?.SetStatus("Select one shared Bowman and a living horror to attack.");
        return false;
    }

    private static void ReceiveAttack(string[] parts)
    {
        if (parts.Length != 8 || !Integer(parts[4], out var actor) || actor < 0 || !Integer(parts[5], out var horror) || horror < 0
            || !Integer(parts[6], out var command) || !IsAttackCommand((CommandType)command)
            || parts[7] is not ("0" or "1") || !AcceptRequest(parts[3], out var number))
            return;
        var unit = SkirmishWorld.FindHostPlayerUnit(actor);
        var target = SkirmishWorld.FindHostHorror(horror);
        var accepted = IsBowman(unit) && target != null && GameHooks.TryAttack(unit, target, (CommandType)command, parts[7] == "1");
        if (accepted)
            log.LogInfo($"Co-op host accepted guest attack {number} Bowman={actor} horror={horror} command={(CommandType)command}.");
        Record(number, accepted);
    }

    private static bool IsAttackCommand(CommandType command) => command is CommandType.Attack or CommandType.MoveAggressive;

    private static void TraceAttackOrder(HumanUnitFSMMind __instance, OrderResult __result)
    {
        if (!SkirmishWorld.PublishingAnimation || __result?.TryCast<InteractionOrderResult>()?.interaction is not { } interaction)
            return;
        var target = interaction.interactable?.GetWorldEntity();
        SkirmishWorld.TrackAttackGuide(__instance.worldEntity, IsAttackCommand(interaction.commandType) ? target : null);
    }
}
