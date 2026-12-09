using System.Buffers.Binary;
using DigitalSun.Castle;
using UnityEngine;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;
using DeployerList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.PlayerDeployerComponent>;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private const int MaxStockSelection = 50;

    private static bool SendGroupMove(SelectableList selectables, Vector3 destination, bool modifier) =>
        SendGroupMove(selectables, FormattableString.Invariant($"world {destination.x:R} {destination.y:R} {destination.z:R}"), modifier);

    private static bool SendGroupMove(SelectableList selectables, Vector3Int tile, bool modifier) =>
        SendGroupMove(selectables, FormattableString.Invariant($"grid {tile.x} {tile.y} {tile.z}"), modifier);

    private static bool SendGroupMove(SelectableList selectables, string target, bool modifier)
    {
        if (selectables.Count is < 2 or > MaxStockSelection)
            return false;
        Span<byte> packed = stackalloc byte[MaxStockSelection * sizeof(int)];
        var unique = new HashSet<int>();
        var length = 0;
        foreach (var selectable in selectables)
        {
            if (!SkirmishWorld.TryGetPlayerUnit(selectable?.TryCast<WorldEntity>(), out var id))
            {
                connection.SetStatus("Select shared units to move.");
                return false;
            }
            if (!unique.Add(id))
                continue;
            BinaryPrimitives.WriteInt32LittleEndian(packed[length..], id);
            length += sizeof(int);
        }
        return unique.Count >= 2 && SendRequest("group-move",
            FormattableString.Invariant($" {target} {(modifier ? 1 : 0)} {Convert.ToBase64String(packed[..length])}"));
    }

    private static void ReceiveGroupMove(string[] parts)
    {
        if (parts.Length != 10 || parts[4] is not ("grid" or "world") || parts[8] is not ("0" or "1")
            || !TryPosition(parts, out var destination, 5))
            return;
        var grid = parts[4] == "grid";
        var tile = Vector3Int.RoundToInt(destination);
        if (grid && (!Integer(parts[5], out _) || !Integer(parts[6], out _) || !Integer(parts[7], out _)))
            return;
        Span<byte> packed = stackalloc byte[MaxStockSelection * sizeof(int)];
        if (!Convert.TryFromBase64String(parts[9], packed, out var length) || length < 2 * sizeof(int)
            || length % sizeof(int) != 0 || !AcceptRequest(parts[3], out var order))
            return;
        var units = new WorldEntity[length / sizeof(int)];
        var unique = new HashSet<int>();
        for (var index = 0; index < units.Length; index++)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(packed[(index * sizeof(int))..length]);
            var unit = SkirmishWorld.FindHostPlayerUnit(id);
            if (id < 0 || !unique.Add(id) || unit == null)
            {
                Record(order, false);
                return;
            }
            units[index] = unit;
        }
        var accepted = false;
        try
        {
            var modifier = parts[8] == "1";
            accepted = grid ? TryGroupDeploy(units, tile, modifier) : GameHooks.TryGroupWorldMove(units, destination, modifier);
            if (accepted)
                log.LogInfo($"Co-op host dispatched group-move {order} mode={parts[4]} ids={string.Join(",", unique)} destination={destination} modifier={modifier}.");
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op host group-move {order} failed: {error.Message}");
        }
        Record(order, accepted);
    }

    private static bool TryGroupDeploy(WorldEntity[] units, Vector3Int tile, bool modifier)
    {
        var level = GameHooks.Level;
        if (level == null || !level.IsTileInPlayableArea(tile.x, tile.z) || level._voxelWorldManager == null
            || level._voxelWorldManager.OutOfBounds(tile))
            return false;
        GroupDeployerController controller = null;
        var deployers = new DeployerList();
        foreach (var unit in units)
        {
            var deployer = unit.SafeGetAutonomousComponent<PlayerDeployerComponent>();
            if (deployer == null || !deployer.IsComponentInitialized() || !deployer.IsComponentActive()
                || deployer._groupDeployerController == null)
                return false;
            controller ??= deployer._groupDeployerController;
            if (controller.Pointer != deployer._groupDeployerController.Pointer)
                return false;
            deployers.Add(deployer);
        }
        foreach (var unit in units)
            SkirmishWorld.TrackAttackGuide(unit, null);
        Physics.SyncTransforms();
        controller.StartDeployBehaviour(deployers, new Vector3(tile.x, tile.y, tile.z), modifier, !modifier, false);
        return true;
    }
}
