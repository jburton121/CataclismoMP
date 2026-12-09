using System.Text;
using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private const int WorkerRow = 11;
    private const int MaxWorkerVisuals = 2048;
    private const int WorkerTimeoutMs = 1250;
    private static readonly Dictionary<int, AutomaticBuildableComponent> assembling = new();
    private static readonly HashSet<int> activeParticles = new();
    private static readonly HashSet<int> tracedParticles = new();
    private static readonly Dictionary<int, WorkerVisual> workerVisuals = new();
    private static readonly List<int> retiredVisuals = new();
    private static MaterialPropertyBlock workerCapture;

    [Flags]
    private enum WorkerStyle { Wood = 1, Stone = 2, Mineral = 4, Lumberjack = 8, Loop = 16 }

    private readonly record struct WorkerPose(long Stamp, long Ticks, Vector3 Position, float Yaw,
        AnimationType Clip, float Phase, float Alpha, WorkerStyle Style);

    private sealed class WorkerVisual(int owner, int slot)
    {
        internal readonly int Owner = owner;
        internal readonly int Slot = slot;
        internal readonly SortedList<long, WorkerPose> Pending = new();
        internal WorkerPose? Shown;
        internal long LastSeen;
        internal MeshRenderer Renderer;
        internal MaterialPropertyBlock Block;
        internal UnifiedBakedAnimationDataCollection Animations;
    }

    private static void SendWorkers(StringBuilder batch, string header, int owner, HostEntity item)
    {
        if (item.Buildable?.pawns is { } builders)
            foreach (var builder in builders)
                Gatherer(builder);
        var gatherer = item.Gatherer;
        if (gatherer == null)
            return;
        if (gatherer._myGathererPawns is { } workers)
            foreach (var worker in workers)
                Gatherer(worker);
        if (gatherer._travellingPawns is not { } carriers || gatherer.pawnPrefabs is not { } prefabs)
            return;
        foreach (var carrier in carriers)
        {
            if (carrier == null || carrier.visualController is not { } visual
                || visual.mainRenderer is not { } renderer || visual.animator?.currentAnimation is not { } clip)
                continue;
            var mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
            var collection = visual.animator.animationDataCollection;
            for (var i = 0; i < prefabs.Count; i++)
            {
                var prefab = prefabs[i]?.visualController;
                if (mesh != null && prefab?.animator?.animationDataCollection == collection
                    && prefab?.mainRenderer?.GetComponent<MeshFilter>()?.sharedMesh == mesh)
                {
                    Append(carrier.GetInstanceID(), i, renderer, clip.animationType, PawnAnimator_New.AnimationStartTime,
                        PawnAnimator_New.IsAnimationLoop, PawnVisualController.PawnAlpha);
                    break;
                }
            }
        }

        void Gatherer(GathererPawn pawn)
        {
            if (pawn != null && pawn.singleLoopAnimationController is { } animator)
                Append(pawn.GetInstanceID(), -1, pawn.mainRenderer, animator.currentAnimationType,
                    SingleLoopAnimationController.AnimationStartTime, SingleLoopAnimationController.IsAnimationLoop, GathererPawn.PawnAlpha);
        }

        void Append(int id, int slot, MeshRenderer renderer, AnimationType clip, int startId, int loopId, int alphaId)
        {
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return;
            workerCapture ??= new MaterialPropertyBlock();
            renderer.GetPropertyBlock(workerCapture);
            var alpha = workerCapture.HasFloat(alphaId) ? workerCapture.GetFloat(alphaId) : 1f;
            var phase = Time.timeSinceLevelLoad - workerCapture.GetFloat(startId);
            var style = workerCapture.GetFloat(loopId) > 0.5f ? WorkerStyle.Loop : 0;
            if (slot < 0 && workerCapture.GetFloat(GathererPawn.IsLumberjack) > 0.5f)
                style |= WorkerStyle.Lumberjack;
            if (slot >= 0)
            {
                if (workerCapture.GetFloat(PawnVisualController.IsCarryingWood) > 0.5f) style |= WorkerStyle.Wood;
                if (workerCapture.GetFloat(PawnVisualController.IsCarryingStone) > 0.5f) style |= WorkerStyle.Stone;
                if (workerCapture.GetFloat(PawnVisualController.IsCarryingMineral) > 0.5f) style |= WorkerStyle.Mineral;
            }
            var transform = renderer.transform;
            var p = transform.position;
            var row = FormattableString.Invariant(
                $" {id} {owner} {slot} {(int)clip} {(int)style} {p.x:F2} {p.y:F2} {p.z:F2} {transform.eulerAngles.y:F1} {Mathf.Clamp01(alpha):F3} {Mathf.Max(0f, phase):F4}");
            if (header.Length + row.Length > BatchLimit)
                return;
            if (batch.Length + row.Length > BatchLimit)
            {
                connection.Send(batch.ToString(), reliable: false);
                batch.Clear().Append(header);
            }
            batch.Append(row);
        }
    }

    private static void ReceiveWorkers(string[] parts)
    {
        if (parts.Length < 5 + WorkerRow || (parts.Length - 5) % WorkerRow != 0
            || !SkirmishOrders.Counter(parts[3], out var stamp) || !SkirmishOrders.Counter(parts[4], out var ticks))
            return;
        var now = Timestamp;
        for (var i = 5; i < parts.Length; i += WorkerRow)
        {
            if (!SkirmishOrders.Integer(parts[i], out var id) || id == 0
                || !SkirmishOrders.Integer(parts[i + 1], out var owner) || owner < 0 || removals.Contains(owner)
                || !SkirmishOrders.Integer(parts[i + 2], out var slot) || slot < -1
                || !SkirmishOrders.Integer(parts[i + 3], out var clip) || !Enum.IsDefined(typeof(AnimationType), clip)
                || !SkirmishOrders.Integer(parts[i + 4], out var style) || style is < 0 or > 31
                || !SkirmishOrders.TryPosition(parts, out var position, start: i + 5)
                || !SkirmishOrders.Scalar(parts[i + 8], out var yaw) || yaw is < 0 or > 360
                || !SkirmishOrders.Scalar(parts[i + 9], out var alpha) || alpha is < 0 or > 1
                || !SkirmishOrders.Scalar(parts[i + 10], out var phase) || phase < 0)
                continue;
            var pose = new WorkerPose(stamp, ticks, position, yaw, (AnimationType)clip, phase, alpha, (WorkerStyle)style);
            if (workerVisuals.TryGetValue(id, out var visual))
            {
                if (stamp <= (visual.Shown?.Stamp ?? -1))
                    continue;
                if (visual.Owner != owner || visual.Slot != slot)
                {
                    if (visual.Pending.Count != 0 && stamp <= visual.Pending.Keys[^1])
                        continue;
                    ReleaseWorker(id);
                    visual = null;
                }
                else if (visual.Pending.ContainsKey(stamp))
                    continue;
            }
            if (visual == null)
            {
                if (workerVisuals.Count >= MaxWorkerVisuals)
                    continue;
                workerVisuals.Add(id, visual = new WorkerVisual(owner, slot));
            }
            visual.LastSeen = now;
            visual.Pending[stamp] = pose;
            if (visual.Pending.Count > 8)
                visual.Pending.RemoveAt(0);
        }
    }

    private static void PresentWorkVisuals(long now, long stamp, long ticks)
    {
        if (!SkirmishSync.ShowGuestPause)
        {
            activeParticles.Clear();
            foreach (var (owner, buildable) in assembling)
            {
                if (buildable == null || buildable._particleInstanceController?.ParticleSystem is not { } system
                    || system == null || !activeParticles.Add(system.GetInstanceID()))
                    continue;
                CombatEffects.AdvanceParticles(system);
                if (GameHooks.TraceGameplay && tracedParticles.Add(owner))
                    log.LogInfo($"Co-op guest construction particles active for host id={owner}.");
            }
        }

        foreach (var (id, visual) in workerVisuals)
        {
            if (now - visual.LastSeen > WorkerTimeoutMs || removals.Contains(visual.Owner))
            {
                retiredVisuals.Add(id);
                continue;
            }
            while (visual.Pending.Count > 0 && visual.Pending.Keys[0] <= stamp)
            {
                visual.Shown = visual.Pending.Values[0];
                visual.Pending.RemoveAt(0);
            }
            if (visual.Shown is not { } from)
                continue;
            if (visual.Renderer == null && !CreateWorker(visual))
                continue;
            var position = from.Position;
            var yaw = from.Yaw;
            var alpha = from.Alpha;
            if (visual.Pending.Count != 0)
            {
                var next = visual.Pending.Values[0];
                if ((next.Position - from.Position).sqrMagnitude <= 36f)
                {
                    var fraction = (float)(stamp - from.Stamp) / (next.Stamp - from.Stamp);
                    position = Vector3.Lerp(from.Position, next.Position, fraction);
                    yaw = Mathf.LerpAngle(from.Yaw, next.Yaw, fraction);
                    alpha = Mathf.Lerp(from.Alpha, next.Alpha, fraction);
                }
            }
            visual.Renderer.transform.SetPositionAndRotation(position, Quaternion.Euler(0, yaw, 0));
            ApplyWorkerPose(visual, from, alpha, ticks);
        }
        foreach (var id in retiredVisuals)
            ReleaseWorker(id);
        retiredVisuals.Clear();
    }

    private static bool CreateWorker(WorkerVisual visual)
    {
        if (!replicas.TryGetValue(visual.Owner, out var owner) || owner.Entity == null || !owner.Entity.IsPlayerEntity())
            return false;
        var gatherer = owner.Entity.SafeGetAutonomousComponent<SupplyChainResourceGathererComponent>();
        MeshRenderer source;
        if (visual.Slot < 0)
        {
            var manager = gatherer?._workingPawnsManager ?? owner.Buildable?._workingPawnsManager;
            var prefab = manager?.gathererPawnInstance?.GetComponentInChildren<GathererPawn>(true);
            source = prefab?.mainRenderer;
            visual.Animations = prefab?.singleLoopAnimationController?.animationDataCollection;
        }
        else
        {
            var prefabs = gatherer?.pawnPrefabs;
            if (prefabs == null || visual.Slot >= prefabs.Count)
                return false;
            var prefab = prefabs[visual.Slot]?.visualController;
            source = prefab?.mainRenderer;
            visual.Animations = prefab?.animator?.animationDataCollection;
        }
        if (source == null || visual.Animations == null || source.GetComponent<MeshFilter>()?.sharedMesh is not { } mesh)
            return false;
        var body = new GameObject("CataclismoMP worker visual");
        body.layer = source.gameObject.layer;
        body.transform.localScale = source.transform.lossyScale;
        body.AddComponent<MeshFilter>().sharedMesh = mesh;
        var renderer = body.AddComponent<MeshRenderer>();
        renderer.sharedMaterials = source.sharedMaterials;
        renderer.shadowCastingMode = source.shadowCastingMode;
        renderer.receiveShadows = source.receiveShadows;
        visual.Renderer = renderer;
        visual.Block = new MaterialPropertyBlock();
        source.GetPropertyBlock(visual.Block);
        if (GameHooks.TraceGameplay)
            log.LogInfo($"Co-op guest worker visual owner={visual.Owner} type={owner.Entity.GetEntityType()?.name} prefab={source.name} slot={visual.Slot}.");
        return true;
    }

    private static void ApplyWorkerPose(WorkerVisual visual, WorkerPose pose, float alpha, long ticks)
    {
        var block = visual.Block;
        if (visual.Animations.TryGetUnifiedBakedAnimationData(pose.Clip, out var clip) && clip != null)
        {
            var loop = (pose.Style & WorkerStyle.Loop) != 0;
            var seconds = pose.Phase + (float)(Math.Max(0, ticks - pose.Ticks) / (double)TimeSpan.TicksPerSecond);
            var duration = clip.GetAnimationSecondsDuration();
            if (duration > 0f)
                seconds = loop ? seconds % duration : Mathf.Min(seconds, duration);
            var gatherer = visual.Slot < 0;
            block.SetFloat(gatherer ? SingleLoopAnimationController.AnimationStartIndexId : PawnAnimator_New.AnimationStartIndexId, clip.startAnimationIndex);
            block.SetFloat(gatherer ? SingleLoopAnimationController.AnimationLength : PawnAnimator_New.AnimationLength, clip.animationFramesDuration);
            block.SetFloat(gatherer ? SingleLoopAnimationController.IsAnimationLoop : PawnAnimator_New.IsAnimationLoop, loop ? 1f : 0f);
            block.SetFloat(gatherer ? SingleLoopAnimationController.AnimationStartTime : PawnAnimator_New.AnimationStartTime, Time.timeSinceLevelLoad - seconds);
        }
        if (visual.Slot < 0)
        {
            block.SetFloat(GathererPawn.PawnAlpha, alpha);
            block.SetFloat(GathererPawn.IsLumberjack, (pose.Style & WorkerStyle.Lumberjack) != 0 ? 1f : 0f);
        }
        else
        {
            block.SetFloat(PawnVisualController.PawnAlpha, alpha);
            block.SetFloat(PawnVisualController.IsCarryingWood, (pose.Style & WorkerStyle.Wood) != 0 ? 1f : 0f);
            block.SetFloat(PawnVisualController.IsCarryingStone, (pose.Style & WorkerStyle.Stone) != 0 ? 1f : 0f);
            block.SetFloat(PawnVisualController.IsCarryingMineral, (pose.Style & WorkerStyle.Mineral) != 0 ? 1f : 0f);
        }
        visual.Renderer.SetPropertyBlock(block);
    }

    private static void ReleaseWorker(int id)
    {
        if (workerVisuals.Remove(id, out var visual) && visual.Renderer != null)
            UnityEngine.Object.Destroy(visual.Renderer.gameObject);
    }

    private static void ClearWorkVisuals()
    {
        foreach (var visual in workerVisuals.Values)
            if (visual.Renderer != null)
                UnityEngine.Object.Destroy(visual.Renderer.gameObject);
        workerVisuals.Clear();
        workerCapture = null;
        assembling.Clear();
        activeParticles.Clear();
        tracedParticles.Clear();
        retiredVisuals.Clear();
    }
}
