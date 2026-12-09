using DigitalSun.Castle;
using DigitalSun.Castle.FSMBehaviours;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private static bool deploymentInput;

    private static void BeginDeploymentInput(out bool __state)
    {
        __state = deploymentInput;
        deploymentInput = SkirmishSync.IsGuestPlaying;
    }

    private static Exception EndDeploymentInput(bool __state, Exception __exception)
    {
        deploymentInput = __state;
        return __exception;
    }

    private static bool CaptureDeploy(PlayerDeployerComponent deployer, Vector3Int tile, bool aggressive, bool cancel)
    {
        if (deploymentInput && CanOrder && SkirmishWorld.TryGetPlayerUnit(deployer.GetWorldEntity(), out var id))
            SendRequest("deploy", FormattableString.Invariant(
                $" {id} {tile.x} {tile.y} {tile.z} {(aggressive ? 1 : 0)} {(cancel ? 1 : 0)}"));
        return false;
    }

    private static bool CaptureUndeploy(PlayerDeployerComponent __instance)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        if (deploymentInput && CanOrder && SkirmishWorld.TryGetPlayerUnit(__instance.GetWorldEntity(), out var id))
            SendRequest("undeploy", FormattableString.Invariant($" {id}"));
        return false;
    }

    private static bool UseHostDeploymentState(PlayerDeployerComponent __instance, ref bool __result)
    {
        // The native getter also backs CanUndeploy, so expose the replica state during stock capability calls only.
        if (!deploymentInput
            || !SkirmishWorld.TryGetDeploymentState(__instance.GetWorldEntity(), out var state))
            return true;
        __result = state == DeployerState.Deployed;
        return false;
    }

    private static void ReceiveDeploymentOrder(string[] parts)
    {
        var deploy = parts[1] == "deploy";
        if (parts.Length != (deploy ? 10 : 5) || !Integer(parts[4], out var id) || id < 0)
            return;
        Vector3Int tile = default;
        if (deploy)
        {
            if (!Integer(parts[5], out var x) || !Integer(parts[6], out var y) || !Integer(parts[7], out var z)
                || parts[8] is not ("0" or "1") || parts[9] is not ("0" or "1"))
                return;
            tile = new Vector3Int(x, y, z);
        }
        if (!AcceptRequest(parts[3], out var number))
            return;

        var accepted = false;
        var unit = SkirmishWorld.FindHostPlayerUnit(id);
        try
        {
            if (unit != null)
                accepted = deploy
                    ? GameHooks.TryGridMove(number, unit, tile, parts[8] == "1", parts[9] == "1")
                    : TryUndeploy(unit);
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host {parts[1]} {number} for unit {id} failed: {error.Message}");
        }
        if (accepted)
            log.LogInfo($"Co-op host dispatched guest {parts[1]} {number} for unit {id}.");
        Record(number, accepted, deploy ? TileUnavailable : null);
    }

    private static bool TryUndeploy(WorldEntity unit)
    {
        var mind = unit.GetEntityMind()?.TryCast<HumanUnitFSMMind>();
        var deployer = mind?.GetDeployer();
        if (deployer == null || !deployer.IsComponentInitialized() || !deployer.IsComponentActive()
            || deployer.GetDeployerState() != DeployerState.Deployed)
            return false;
        deployer.StartUndeploy(false);
        SkirmishWorld.TrackAttackGuide(unit, null);
        return true;
    }
}
