using System.Globalization;
using System.Text;
using DigitalSun.Castle;
using UnityEngine;
using Object = UnityEngine.Object;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private const int GuideCorners = 12;
    private static Material orderGuideMaterial;

    internal static bool TryGetHorrorId(WorldEntity entity, out int id)
    {
        id = -1;
        return IsLivingHorror(entity) && claimed.TryGetValue(entity.Pointer, out id);
    }

    internal static WorldEntity FindHostHorror(int id) =>
        tracked.TryGetValue(id, out var item) && item.Sent && IsLivingHorror(item.Entity) ? item.Entity : null;

    private static bool IsLivingHorror(WorldEntity entity) =>
        entity != null && entity.IsAlive() && entity.IsHorrorEntity() && entity.TryCast<UnitEntity>() != null;

    internal static void TrackAttackGuide(WorldEntity actor, WorldEntity target)
    {
        if (IsPlayerUnit(actor) && tracked.TryGetValue(actor.GetUniqueID(), out var item))
        {
            item.AttackGuideTarget = IsLivingHorror(target) ? target.GetUniqueID() : -1;
            item.GridMove = null;
        }
    }

    internal static void ClearUnitOrderTracking(SelectableList units)
    {
        if (guest || match == null || units == null)
            return;
        foreach (var selection in units)
            TrackAttackGuide(selection?.TryCast<WorldEntity>(), null);
    }

    private static void SendOrderGuide(int id, HostEntity item)
    {
        var target = item.AttackGuideTarget;
        if (target >= 0 && FindHostHorror(target) == null)
            target = -1;
        var agent = item.Entity.TryCast<UnitEntity>()?.GetNavAgent()?.TryCast<CastleAgentNavMeshBased>();
        var path = agent != null && agent.hasPath ? agent._myPath : null;
        var hasRoute = path != null && path.status != CastlePathStatus.PathInvalid && item.GridMove is not { Interrupted: true };
        if (!hasRoute && target < 0 && item.PublishedOrderGuide == null)
            return;

        var packet = new StringBuilder(FormattableString.Invariant($"match guide {match} {id} {target}"));
        if (hasRoute)
        {
            var destination = path.GetPathDestination();
            var deployer = item.Entity.SafeGetAutonomousComponent<PlayerDeployerComponent>();
            if (item.GridMove is { } exact)
                AppendPosition(packet, exact.Center);
            else
                AppendPosition(packet, deployer != null && deployer.IsMovingToDeployPosition()
                    && deployer.GetCenteredDeployPosition(out var center) ? center : destination);
            var corners = path.GetPathCorners(out var first);
            if (corners != null && first >= 0)
            {
                // shortcut: show the upcoming corners within one packet, split the path if longer routes need to be visible at once.
                var end = Math.Min(corners.Length, first + GuideCorners);
                for (var i = first; i < end; i++)
                    if (corners[i] is { } corner)
                        AppendPosition(packet, corner.CornerPosition);
                if (end == corners.Length && end - first < GuideCorners)
                    AppendPosition(packet, destination);
            }
        }
        var message = packet.ToString();
        if (message.Length <= BatchLimit && message != item.PublishedOrderGuide && connection.Send(message))
            item.PublishedOrderGuide = hasRoute || target >= 0 ? message : null;
    }

    private static void AppendPosition(StringBuilder packet, Vector3 p) =>
        packet.Append(CultureInfo.InvariantCulture, $" {p.x:F2} {p.y:F2} {p.z:F2}");

    private static void ReceiveOrderGuide(string[] parts)
    {
        if (parts.Length < 5 || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || !replica.Unit || !IsPlayerUnit(replica.Entity)
            || !SkirmishOrders.Integer(parts[4], out var target) || target < -1 || target == id)
            return;
        Vector3? destination = null;
        var remaining = parts.Length - 5;
        if (remaining % 3 != 0 || remaining > (1 + GuideCorners) * 3)
            return;
        var route = Array.Empty<Vector3>();
        if (remaining > 0)
        {
            if (!SkirmishOrders.TryPosition(parts, out var point, 5))
                return;
            destination = point;
            route = new Vector3[remaining / 3 - 1];
            for (var i = 0; i < route.Length; i++)
                if (!SkirmishOrders.TryPosition(parts, out route[i], 8 + i * 3))
                    return;
        }
        if (destination == null && target < 0)
        {
            replica.Guide?.Dispose();
            replica.Guide = null;
            return;
        }
        var guide = replica.Guide ??= new OrderGuide();
        if (GameHooks.TraceGameplay && (guide.Target != target || guide.Destination != destination))
            log.LogInfo($"Co-op guest order guide unit={id} target={target} destination={destination} corners={route.Length}.");
        guide.Target = target;
        guide.Destination = destination;
        guide.Route = route;
    }

    private static void ClearOrderGuideMaterial()
    {
        if (orderGuideMaterial != null)
            Object.Destroy(orderGuideMaterial);
        orderGuideMaterial = null;
    }

    private sealed class OrderGuide
    {
        private static readonly Color attackColor = new(1f, 0.30f, 0.22f, 0.91f);
        private static readonly Vector3 lift = new(0f, 0.12f, 0f);
        internal int Target = -1;
        internal Vector3? Destination;
        internal Vector3[] Route;
        private LineRenderer path;
        private MeshRenderer destinationMarker;
        private Vector3 markerOffset;
        private LineRenderer attackLine;
        private LineRenderer attackMarker;

        internal void Present(WorldEntity actor)
        {
            var visible = actor != null && actor.IsAlive() && actor.AreVisualsEnabled();
            if (visible && Destination is { } destination)
            {
                if (path == null || destinationMarker == null)
                    CopyMovementVisuals(actor);
                if (Route.Length > 0 && path != null)
                {
                    path.enabled = true;
                    if (path.positionCount != Route.Length + 1)
                        path.positionCount = Route.Length + 1;
                    path.SetPosition(0, actor.transform.position + lift);
                    for (var i = 0; i < Route.Length; i++)
                        path.SetPosition(i + 1, Route[i] + lift);
                }
                else if (path != null)
                    path.enabled = false;
                if (destinationMarker != null)
                {
                    destinationMarker.transform.position = destination + markerOffset;
                    destinationMarker.enabled = true;
                }
            }
            else
            {
                if (path != null) path.enabled = false;
                if (destinationMarker != null) destinationMarker.enabled = false;
            }

            var target = Target >= 0 ? FindReplica(Target) : null;
            if (visible && IsLivingHorror(target) && target.AreVisualsEnabled())
            {
                var point = target.transform.position + lift;
                Mark(ref attackMarker, "Attack target", point, attackColor, 0.62f, 12);
                if ((attackLine ??= CreateLine("Attack order", attackColor)) is { } line)
                {
                    line.enabled = true;
                    line.positionCount = 2;
                    line.SetPosition(0, actor.transform.position + lift);
                    line.SetPosition(1, point);
                }
            }
            else
            {
                if (attackLine != null) attackLine.enabled = false;
                if (attackMarker != null) attackMarker.enabled = false;
            }
        }

        private void CopyMovementVisuals(WorldEntity actor)
        {
            var deployer = actor.SafeGetAutonomousComponent<PlayerDeployerComponent>();
            if (deployer == null || deployer.pathRenderer == null || deployer.reservedPlayerDeployerBase?.reservedAreaRenderer == null)
            {
                foreach (var replica in replicas.Values)
                {
                    if (!IsPlayerUnit(replica.Entity))
                        continue;
                    var candidate = replica.Entity.SafeGetAutonomousComponent<PlayerDeployerComponent>();
                    if (candidate != null && candidate.pathRenderer != null && candidate.reservedPlayerDeployerBase?.reservedAreaRenderer != null)
                    {
                        deployer = candidate;
                        break;
                    }
                }
            }
            if (deployer == null)
                return;

            var source = deployer.pathRenderer;
            if (path == null && source != null)
            {
                path = new GameObject("Co-op stock move path").AddComponent<LineRenderer>();
                path.gameObject.layer = source.gameObject.layer;
                path.sharedMaterials = source.sharedMaterials;
                path.useWorldSpace = true;
                path.textureMode = source.textureMode;
                path.textureScale = source.textureScale;
                path.alignment = source.alignment;
                path.widthCurve = source.widthCurve;
                path.widthMultiplier = source.widthMultiplier;
                path.colorGradient = source.colorGradient;
                path.numCapVertices = source.numCapVertices;
                path.numCornerVertices = source.numCornerVertices;
                path.shadowCastingMode = source.shadowCastingMode;
                path.sortingLayerID = source.sortingLayerID;
                path.sortingOrder = source.sortingOrder;
                var properties = new MaterialPropertyBlock();
                source.GetPropertyBlock(properties);
                if (deployer._worldUIGlobalVariables != null)
                    properties.SetColor(PlayerDeployerComponent.PathColorShaderID, deployer._worldUIGlobalVariables.unitPathColor);
                var dashSize = PlayerDeployerComponent.PathLinesSizeShaderID;
                if (!properties.HasFloat(dashSize) && source.sharedMaterial != null && source.sharedMaterial.HasProperty(dashSize))
                    properties.SetFloat(dashSize, Mathf.Abs(source.sharedMaterial.GetFloat(dashSize)));
                // The packet already starts at the remaining path, so the stock shader should draw it from the beginning.
                properties.SetFloat(PlayerDeployerComponent.DrawPercentageFrom, 0f);
                path.SetPropertyBlock(properties);
                if (GameHooks.TraceGameplay)
                    log.LogInfo($"Co-op guest stock move path renderer material={source.sharedMaterial?.name}.");
            }

            var template = deployer.reservedPlayerDeployerBase;
            if (destinationMarker != null || template == null || template.reservedAreaRenderer is not { } marker || marker == null
                || marker.GetComponent<MeshFilter>()?.sharedMesh is not { } mesh || mesh == null
                || template.reservedAreaCenter is not { } center || center == null)
                return;
            var visual = new GameObject("Co-op stock move destination");
            visual.layer = marker.gameObject.layer;
            visual.AddComponent<MeshFilter>().sharedMesh = mesh;
            destinationMarker = visual.AddComponent<MeshRenderer>();
            destinationMarker.sharedMaterials = marker.sharedMaterials;
            destinationMarker.shadowCastingMode = marker.shadowCastingMode;
            destinationMarker.sortingLayerID = marker.sortingLayerID;
            destinationMarker.sortingOrder = marker.sortingOrder;
            var block = new MaterialPropertyBlock();
            template.RefreshShaderVariables();
            marker.GetPropertyBlock(block);
            block.SetColor(PlayerDeployerBase.AreaColorId, template.GetValidSuperselectedColor());
            destinationMarker.SetPropertyBlock(block);
            visual.transform.rotation = marker.transform.rotation;
            visual.transform.localScale = marker.transform.lossyScale;
            var meshCenter = visual.transform.TransformVector(mesh.bounds.center);
            markerOffset = new Vector3(-meshCenter.x, marker.transform.position.y - center.position.y, -meshCenter.z);
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest stock destination renderer mesh={mesh.name} material={marker.sharedMaterial?.name}.");
        }

        private static void Mark(ref LineRenderer marker, string name, Vector3 point, Color color, float radius, int sides)
        {
            marker ??= CreateLine(name, color);
            if (marker == null)
                return;
            marker.enabled = true;
            marker.loop = true;
            if (marker.positionCount != sides)
                marker.positionCount = sides;
            for (var i = 0; i < sides; i++)
            {
                var angle = 2f * Mathf.PI * i / sides;
                marker.SetPosition(i, point + new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius));
            }
        }

        private static LineRenderer CreateLine(string name, Color color)
        {
            if (orderGuideMaterial == null)
            {
                var shader = Shader.Find("Sprites/Default");
                if (shader == null)
                    return null;
                orderGuideMaterial = new Material(shader);
            }
            var visual = new GameObject($"Co-op {name}").AddComponent<LineRenderer>();
            visual.sharedMaterial = orderGuideMaterial;
            visual.useWorldSpace = true;
            visual.startColor = visual.endColor = color;
            visual.startWidth = visual.endWidth = 0.08f;
            return visual;
        }

        internal void Dispose()
        {
            if (path != null) Object.Destroy(path.gameObject);
            if (destinationMarker != null) Object.Destroy(destinationMarker.gameObject);
            if (attackLine != null) Object.Destroy(attackLine.gameObject);
            if (attackMarker != null) Object.Destroy(attackMarker.gameObject);
        }
    }
}
