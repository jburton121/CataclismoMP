using DigitalSun.Castle;
using UnityEngine;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;
using DeployState = DigitalSun.Castle.FSMBehaviours.HumanUnitFSMMind._TryDeployState_d__101;
using DeployerList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.PlayerDeployerComponent>;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private const string TileUnavailable = "tile-unavailable";
    private static IntPtr exactDeployUnit;

    private static bool CaptureGridMove(DeployManager __instance, SelectableList __0, Vector3Int __1, bool __2)
    {
        if (!SkirmishSync.IsGuestPlaying)
        {
            SkirmishWorld.ClearUnitOrderTracking(__0);
            return true;
        }
        if (CanOrder && __0?.Count == 1 && SkirmishWorld.TryGetPlayerUnit(__0[0]?.TryCast<WorldEntity>(), out var id))
        {
            if (SendRequest("grid-move", FormattableString.Invariant($" {id} {__1.x} {__1.y} {__1.z} {(__2 ? 1 : 0)}")))
                __instance.ClearDeployersBrush();
        }
        else if (CanOrder && __0?.Count > 1)
        {
            if (SendGroupMove(__0, __1, __2))
                __instance.ClearDeployersBrush();
        }
        else
            connection?.SetStatus("Select shared units to move.");
        return false;
    }

    private static void ReceiveGridMove(string[] parts)
    {
        if (parts.Length != 9 || !Integer(parts[4], out var id) || id < 0
            || !Integer(parts[5], out var x) || !Integer(parts[6], out var y) || !Integer(parts[7], out var z)
            || parts[8] is not ("0" or "1") || !AcceptRequest(parts[3], out var number))
            return;
        var unit = SkirmishWorld.FindHostPlayerUnit(id);
        if (unit == null)
        {
            Record(number, false);
            return;
        }
        var tile = new Vector3Int(x, y, z);
        var accepted = false;
        try
        {
            accepted = GameHooks.TryGridMove(number, unit, tile, parts[8] == "1");
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op grid move {number} unit={id} tile={tile} failed: {error.Message}");
        }
        Record(number, accepted, TileUnavailable);
    }

    private static bool AllowNativeDeployCommand(PlayerDeployerComponent __instance, Vector3Int __0, bool __1, bool __2)
    {
        if (SkirmishSync.IsGuestPlaying)
            return CaptureDeploy(__instance, __0, __1, __2);
        if (!SkirmishWorld.PublishingAnimation)
            return true;
        var unit = __instance.GetWorldEntity();
        if (exactDeployUnit != IntPtr.Zero && unit != null && unit.Pointer == exactDeployUnit)
            return false;
        SkirmishWorld.ClearGridMove(unit);
        return true;
    }

    private static void BeginGridDeployCheck(DeployState __instance, out IntPtr __state)
    {
        __state = exactDeployUnit;
        var unit = SkirmishWorld.PublishingAnimation ? __instance.__4__this?.worldEntity : null;
        exactDeployUnit = SkirmishWorld.HasGridMove(unit) ? unit.Pointer : IntPtr.Zero;
    }

    private static Exception EndGridDeployCheck(IntPtr __state, Exception __exception)
    {
        exactDeployUnit = __state;
        return __exception;
    }

    private static bool AllowNativeGroupRetry(DeployerList __0)
    {
        // TryDeployState's recovery submits a single deployer with a new target.
        if (exactDeployUnit == IntPtr.Zero || __0?.Count != 1)
            return true;
        var unit = __0[0]?.GetWorldEntity();
        return unit == null || unit.Pointer != exactDeployUnit;
    }

    private static void GridMoveArrived(PlayerDeployerComponent __instance)
    {
        if (SkirmishWorld.PublishingAnimation)
            SkirmishWorld.CompleteGridMove(__instance.GetWorldEntity(), interrupted: false);
    }

    private static void GridMoveInterrupted(PlayerDeployerComponent __instance)
    {
        if (SkirmishWorld.PublishingAnimation)
            SkirmishWorld.CompleteGridMove(__instance.GetWorldEntity(), interrupted: true);
    }

    private static void ReceiveGridResult(string[] parts)
    {
        if (parts.Length != 7 || !Integer(parts[3], out var order) || order <= 0
            || !Integer(parts[4], out var unit) || unit < 0 || !Counter(parts[6], out var stamp))
            return;
        if (parts[5] == "interrupted")
            connection.SetStatus($"Tile move {order} was interrupted.");
        else if (parts[5] == "arrived")
            SkirmishWorld.TraceGridArrival(unit, order, stamp);
    }
}
