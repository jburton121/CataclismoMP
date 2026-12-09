using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private readonly record struct RangeSample(Vector3 Center, float Minimum, float Maximum, float Height);
    private readonly record struct DeploymentSample(DeployerState State, RangeSample? Range);

    internal static bool TryGetDeploymentState(WorldEntity entity, out DeployerState state)
    {
        state = default;
        if (entity == null || !claimed.TryGetValue(entity.Pointer, out var id)
            || !replicas.TryGetValue(id, out var replica) || replica.Deployment is not { } sample)
            return false;
        state = sample.State;
        return true;
    }

    private static DeployableRangeVisual GetRangeVisual(PlayerDeployerComponent deployer) =>
        deployer.myDeployable?.GetDeployableRangeVisual();

    private static void SendDeployment(int id, HostEntity item, long stamp)
    {
        var deployer = item.Entity.SafeGetAutonomousComponent<PlayerDeployerComponent>();
        if (deployer == null || !deployer.IsComponentInitialized())
            return;
        var state = deployer.GetDeployerState();
        RangeSample? range = null;
        if (state == DeployerState.Deployed && GetRangeVisual(deployer) is { } visual && visual != null
            && visual.myRenderer != null && visual._materialPropertyBlock is { } properties)
        {
            var scale = visual.myRenderer.transform.localScale;
            var maximum = scale.x * 0.5f;
            var minimum = properties.GetFloat(DeployableRangeVisual.InnerDonutId) * maximum;
            if (ValidRange(minimum, maximum, scale.y))
            {
                var center = deployer.GetCenteredDeployPosition(out var reserved) ? reserved : item.Entity.transform.position;
                range = new RangeSample(center, minimum, maximum, scale.y);
            }
        }
        var sample = new DeploymentSample(state, range);
        if (sample == item.PublishedDeployment)
            return;
        var packet = FormattableString.Invariant($"match deployment {match} {id} {(int)state} {stamp}");
        if (range is { } ring)
            packet += FormattableString.Invariant(
                $" {ring.Center.x:R} {ring.Center.y:R} {ring.Center.z:R} {ring.Minimum:R} {ring.Maximum:R} {ring.Height:R}");
        if (connection.Send(packet))
        {
            item.PublishedDeployment = sample;
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op host deployment id={id} state={state} stamp={stamp} range={range}.");
        }
    }

    private static bool ValidRange(float minimum, float maximum, float height) =>
        minimum >= 0f && minimum <= maximum && maximum is > 0f and <= 1000f && height is > 0f and <= 1000f;

    private static void ReceiveDeployment(string[] parts)
    {
        if (parts.Length is not (6 or 12) || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || !replica.Unit || !IsPlayerUnit(replica.Entity)
            || !SkirmishOrders.Integer(parts[4], out var value) || !Enum.IsDefined(typeof(DeployerState), value)
            || !SkirmishOrders.Counter(parts[5], out var stamp))
            return;
        var state = (DeployerState)value;
        RangeSample? range = null;
        if (parts.Length == 12)
        {
            if (state != DeployerState.Deployed || !SkirmishOrders.TryPosition(parts, out var center, start: 6)
                || !SkirmishOrders.Scalar(parts[9], out var minimum) || !SkirmishOrders.Scalar(parts[10], out var maximum)
                || !SkirmishOrders.Scalar(parts[11], out var height) || !ValidRange(minimum, maximum, height))
                return;
            range = new RangeSample(center, minimum, maximum, height);
        }
        var pending = replica.PendingDeployment ??= new();
        if (pending.Count == 32)
            pending.Dequeue();
        pending.Enqueue((stamp, new DeploymentSample(state, range)));
    }

    private static void PresentDeployment(int id, Replica replica, long stamp)
    {
        while (replica.PendingDeployment.TryPeek(out var next) && next.Stamp <= stamp)
        {
            replica.PendingDeployment.Dequeue();
            replica.Deployment = next.Sample;
            if (GameHooks.TraceGameplay)
                log.LogInfo($"Co-op guest deployment id={id} state={next.Sample.State} stamp={next.Stamp} range={next.Sample.Range}.");
        }
        var entity = replica.Entity;
        if (entity == null || replica.Deployment is not { } sample || (sample.Range == null && replica.PresentedRange == null))
            return;
        var deployer = entity.SafeGetAutonomousComponent<PlayerDeployerComponent>();
        if (deployer == null)
            return;
        if (deployer.IsPlanningDeployment())
        {
            replica.PresentedRange = null;
            return;
        }
        var visual = GetRangeVisual(deployer);
        if (visual == null || visual.myRenderer == null || visual.myTransform == null)
            return;
        if (sample.Range is not { } range)
        {
            visual.SetVisibility(false);
            replica.PresentedRange = null;
            return;
        }
        if (replica.PresentedRange != range)
        {
            visual.SetRange(range.Minimum, range.Maximum, range.Height);
            replica.PresentedRange = range;
        }
        visual.myTransform.position = range.Center;
        var visible = entity.IsAlive() && entity.AreVisualsEnabled() && (entity.IsSelected() || deployer._forceShowAttackRange);
        if (visual.myRenderer.enabled != visible)
            visual.SetVisibility(visible);
    }
}
