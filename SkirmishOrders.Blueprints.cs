using DigitalSun.Castle;
using UnityEngine;
using BlueprintPlacement = DigitalSun.Castle.BlueprintController._StartInstanceBluePrintAtFlow_d__95;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private const int BlueprintBuildWindow = 32;
    private static readonly HashSet<int> pendingBlueprintReceipts = new();
    private static bool forwardingBlueprintPieces;
    private static bool blueprintSendFailed;
    private static int blueprintPieceCount;
    private static int blueprintPiecesSent;

    private static bool BeginBlueprintStep(BlueprintPlacement __instance, ref bool __result, out bool __state)
    {
        __state = false;
        if (!SkirmishSync.IsGuestPlaying)
            return true;

        if (__instance.__1__state == 0)
        {
            blueprintPiecesSent = 0;
            blueprintSendFailed = false;
            var pieces = __instance.blueprint?.GetDiscreteEntityDataList();
            blueprintPieceCount = pieces?.Count ?? 0;
            if (blueprintPieceCount == 0)
                return StopBlueprint(__instance, "The selected blueprint has no pieces.", ref __result);
            foreach (var piece in pieces)
            {
                if (piece == null || piece.IsImproved())
                    return StopBlueprint(__instance, "Guest blueprints require standard pieces without upgrades.", ref __result);
            }
        }

        if (!CanOrder || blueprintSendFailed)
            return StopBlueprint(__instance, $"Guest blueprint stopped after sending {blueprintPiecesSent} of {blueprintPieceCount} placements.", ref __result);

        if (pendingBlueprintReceipts.Count >= BlueprintBuildWindow)
        {
            __instance.__2__current = null;
            __result = true;
            return false;
        }

        __state = forwardingBlueprintPieces = true;
        return true;
    }

    private static Exception EndBlueprintStep(Exception __exception, bool __state, bool __result)
    {
        if (__state)
        {
            forwardingBlueprintPieces = false;
            if (__exception == null && !__result)
                connection?.SetStatus($"Guest blueprint sent {blueprintPiecesSent} of {blueprintPieceCount} placements to host.");
        }
        return __exception;
    }

    private static bool StopBlueprint(BlueprintPlacement placement, string status, ref bool result)
    {
        result = false;
        placement.__1__state = -1;
        placement.__2__current = null;
        placement.callBack?.Invoke();
        connection?.SetStatus(status);
        return false;
    }

    private static bool CaptureBlueprintPiece(EntityType __0, Vector3 __1, Rotation __2, bool __3,
        ref DiscreteEntity __5, ref bool __result)
    {
        if (!forwardingBlueprintPieces)
            return true;

        // The stock iterator already applied the blueprint rotation and prefab pivot correction.
        __5 = null;
        __result = false;
        if (__3 || __0?.TryCast<DiscreteEntityType>() == null)
            return false;
        var position = new Vector3(SnapBlueprintCoordinate(__1.x), SnapBlueprintCoordinate(__1.y), SnapBlueprintCoordinate(__1.z));
        if (!WithinCoordinateLimit(position.x) || !WithinCoordinateLimit(position.y) || !WithinCoordinateLimit(position.z))
            return false;
        if (SendRequest("build", (int)__2, position, __0.name))
        {
            pendingBlueprintReceipts.Add(request);
            ++blueprintPiecesSent;
        }
        else
            blueprintSendFailed = true;
        return false;
    }

    private static float SnapBlueprintCoordinate(float value)
    {
        var rounded = MathF.Round(value);
        return MathF.Abs(value - rounded) <= 0.001f ? rounded : value;
    }
}
