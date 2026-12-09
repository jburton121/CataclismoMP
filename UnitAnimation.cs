using BepInEx.Logging;
using DigitalSun.Castle;
using HarmonyLib;
using UnityEngine;

namespace CataclismoMP;

internal sealed class UnitAnimation
{
    internal const int Baked = 1;
    internal const int Mecanim = 2;
    private static readonly HashSet<IntPtr> driven = new();
    private static readonly HashSet<(string Asset, int Kind, int Clip)> logged = new();
    private static readonly HashSet<string> missing = new();
    private static readonly Dictionary<string, int> tracedUnits = new();
    private static ManualLogSource log;
    private static bool trace;
    private readonly BakedCastleAnimatorComponent baked;
    private readonly Animator animator;
    private readonly IrisVFXController iris;
    private readonly ParticleSystem[] irisParticles;
    private readonly WorldEntity entity;
    private readonly string asset;
    private readonly int hostId;
    private readonly AnimationPlayback playback = new();
    private readonly List<WorldEntityPropertyBlockCollection> blocks = new();
    private int instance;
    private int hostKind;
    private int hostClip;
    private float hostPhase;
    private int appliedInstance;
    private int appliedClip;
    private int appliedKind;
    private bool appliedStop;
    private bool failed;
    private long nextPose;
    private float lastPhase = float.NaN;
    private float eventPhase;
    private readonly List<(float Time, EntityAction Action, bool Repeat)> soundMarkers = new();
    private float markerDuration;
    private float lastBakedFrame;
    private bool bakedLoop;
    private bool irisFailed;
    private long lastCorrectionStamp = -1;

    internal UnitAnimation(WorldEntity entity, int hostId)
    {
        this.entity = entity;
        this.hostId = hostId;
        asset = entity.GetEntityType()?.name ?? "unknown unit";
        try
        {
            var component = entity.SafeGetAutonomousComponent<CastleAnimatorComponent>();
            baked = component?.TryCast<BakedCastleAnimatorComponent>()
                ?? entity.GetComponentInChildren<BakedCastleAnimatorComponent>(true);
            if (baked == null)
                animator = component?.TryCast<UnityAnimatorComponent>()?.animator
                    ?? entity.GetComponentInChildren<Animator>(true);
            if (baked != null && SkirmishSync.IsGuestPlaying && asset == "EntityType_RTS_Human_TheGirl")
            {
                iris = entity.GetComponentInChildren<IrisVFXController>(true);
                if (iris != null)
                    irisParticles = [iris.DeployIdleParticles, iris.DeployAttackParticles, iris.ShieldPreParticles,
                        iris.Attack2Particles, iris.OrbParticles, iris.SummonParticlesLeft, iris.SummonParticlesRight];
            }
            if (baked == null && animator == null && missing.Add(asset))
                log.LogWarning($"Co-op could not find a unit animator for {asset}.");
        }
        catch (Exception error)
        {
            failed = true;
            log.LogWarning($"Co-op animator lookup failed for {asset}: {error.Message}");
        }
    }

    internal static void Install(Harmony harmony, ManualLogSource logger, bool tracing)
    {
        log = logger;
        trace = tracing;
        Patch("Update", [], nameof(NativeUpdate), null);
        Patch(nameof(BakedCastleAnimatorComponent.StartAnimation), [typeof(AnimationType), typeof(bool)], null, nameof(NativeStarted));
        Patch(nameof(BakedCastleAnimatorComponent.StopCurrentRunningAnimation), [], nameof(NativeStopping), nameof(NativeStopped));

        void Patch(string name, Type[] args, string before, string after)
        {
            var method = AccessTools.DeclaredMethod(typeof(BakedCastleAnimatorComponent), name, args);
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                throw new MissingMethodException(nameof(BakedCastleAnimatorComponent), name);
            harmony.Patch(method,
                prefix: before != null ? new HarmonyMethod(typeof(UnitAnimation), before) : null,
                postfix: after != null ? new HarmonyMethod(typeof(UnitAnimation), after) : null);
        }
    }

    private static bool NativeUpdate(BakedCastleAnimatorComponent __instance) =>
        !SkirmishSync.IsGuestPlaying || !driven.Contains(__instance.Pointer);

    private static void NativeStarted(BakedCastleAnimatorComponent __instance) =>
        SkirmishWorld.RecordAnimationTransition(__instance);

    private static void NativeStopping(BakedCastleAnimatorComponent __instance, out bool __state) =>
        __state = SkirmishWorld.PublishingAnimation && __instance.hasCurrentAnimation;

    private static void NativeStopped(BakedCastleAnimatorComponent __instance, bool __state)
    {
        if (__state && !__instance.hasCurrentAnimation)
            SkirmishWorld.RecordAnimationTransition(__instance);
    }

    internal static void Reset()
    {
        driven.Clear();
        logged.Clear();
        missing.Clear();
        tracedUnits.Clear();
    }

    internal void Release()
    {
        if (baked != null)
            driven.Remove(baked.Pointer);
    }

    internal (int Kind, int Clip, float Phase, float Rate, bool Loop) Capture()
    {
        if (failed)
            return default;
        try
        {
            if (baked != null && baked.hasCurrentAnimation && baked.currentRunningAnimation is { } current)
                return (Baked, (int)current.animationType, baked.animatorTime, 1f, current.loop);
            if (animator != null && animator.runtimeAnimatorController != null)
            {
                var state = animator.GetCurrentAnimatorStateInfo(0);
                if (state.m_FullPath != 0)
                {
                    var rate = state.m_Length > 0f ? state.m_Speed * state.m_SpeedMultiplier / state.m_Length : 0f;
                    return (Mecanim, state.m_FullPath, Mathf.Max(0f, state.m_NormalizedTime), Mathf.Clamp(rate, 0f, 64f), state.loop);
                }
            }
        }
        catch (Exception error)
        {
            failed = true;
            log.LogWarning($"Co-op host could not capture animation for {asset}: {error.Message}");
        }
        return default;
    }

    internal bool Matches(BakedCastleAnimatorComponent component) =>
        baked != null && component.Pointer == baked.Pointer;

    internal AnimationSample CaptureNetwork(long stamp, long ticks, bool transition = false)
    {
        var state = Capture();
        if (state.Kind != 0 && (transition || state.Kind != hostKind || state.Clip != hostClip
            || state.Kind == Mecanim && state.Phase + 0.15f < hostPhase))
            instance++;
        if (transition && state.Kind == 0 && hostKind == 0)
            return default;
        hostKind = state.Kind;
        hostClip = state.Clip;
        hostPhase = state.Phase;
        return new AnimationSample(stamp, ticks, instance, state.Kind, state.Clip, state.Phase, state.Rate, state.Loop, transition);
    }

    internal void Queue(AnimationSample sample) => playback.Queue(sample);

    internal void TraceRegistration()
    {
        if (trace && asset is "EntityType_RTS_Human_Reinforcement_Ranged_Parabolic-01" or "EntityType_RTS_Horror_Melee-01")
            tracedUnits.TryAdd(asset, hostId);
    }

    internal void TraceTransition(string role, AnimationSample sample, float elapsed, long stamp)
    {
        if (!IsTraced())
            return;
        var clipName = sample.Kind == Baked ? ((AnimationType)sample.Clip).ToString() : sample.Clip.ToString();
        var action = sample.Kind == 0 ? "stop" : "start";
        log.LogInfo($"Co-op {role} animation {action} id={hostId} clip={clipName} instance={sample.Instance} "
            + $"stamp={sample.Stamp} phase={elapsed:F3} lateMs={Math.Max(0, stamp - sample.Stamp)}.");
    }

    private bool IsTraced() => trace && tracedUnits.TryGetValue(asset, out var traced) && traced == hostId;

    internal static bool IsDeathClip(AnimationType type) =>
        type is AnimationType.Death01 or AnimationType.Death02 or AnimationType.ArcherSitDeath
            or AnimationType.ArcherSitExtendedDeath;

    internal PropertyBlocksVisualsContainer BakedVisuals => baked != null ? baked._visualsContainer : null;

    internal AnimationType FindDeathClip()
    {
        if (baked != null && baked.currentRunningAnimation != null)
        {
            var current = baked.currentRunningAnimation.animationType;
            if (IsDeathClip(current))
                return current;
            var name = current.ToString();
            if (name.StartsWith("ArcherSit", StringComparison.Ordinal))
                return name.Contains("Extended", StringComparison.Ordinal)
                    ? AnimationType.ArcherSitExtendedDeath : AnimationType.ArcherSitDeath;
        }
        return AnimationType.Death01;
    }

    internal UnifiedBakedAnimationData FindBakedDeath(AnimationType selected)
    {
        if (baked == null)
            return null;
        var clips = baked.GetAllAnimations();
        return clips.TryGetValue(selected, out var data) || clips.TryGetValue(AnimationType.Death01, out data)
            || clips.TryGetValue(AnimationType.Death02, out data) ? data : null;
    }

    internal AnimationClip FindUnityDeathClip()
    {
        if (animator == null || animator.runtimeAnimatorController == null)
            return null;
        foreach (var candidate in animator.runtimeAnimatorController.animationClips)
            if (candidate != null && (candidate.name.Contains("death", StringComparison.OrdinalIgnoreCase)
                || candidate.name.Contains("die", StringComparison.OrdinalIgnoreCase)))
                return candidate;
        return null;
    }

    internal void Present(long now, long stamp, long ticks)
    {
        AdvanceIrisParticles();
        if (failed || now < nextPose)
            return;
        nextPose = now + 33;
        var (sample, elapsed, stopped) = playback.Advance(stamp, ticks);
        if (sample.Kind == 0)
            return;
        var changed = appliedInstance != sample.Instance || appliedKind != sample.Kind || appliedClip != sample.Clip;

        try
        {
            if (sample.Kind == Baked && baked != null)
            {
                if (changed)
                {
                    if (!ApplyBakedClip((AnimationType)sample.Clip, elapsed))
                        return;
                    eventPhase = sample.Phase - (sample.Transition ? 0.0001f : 0f);
                    SetIrisAnimation((AnimationType)sample.Clip);
                }
                if (!bakedLoop)
                    elapsed = Mathf.Min(elapsed, lastBakedFrame);
                if (!changed && stopped == appliedStop && MathF.Abs(lastPhase - elapsed) < 0.001f)
                    return;
                PresentSounds(elapsed);
                if (iris != null && !irisFailed)
                    baked.animatorTime = elapsed;
                var start = Time.timeSinceLevelLoad - elapsed;
                foreach (var block in blocks)
                    block.SetFloat(BakedCastleAnimatorComponent.AnimationStartTime, start, true);
            }
            else if (sample.Kind == Mecanim && animator != null)
            {
                if (!sample.Loop)
                    elapsed = Mathf.Min(elapsed, 0.9999f);
                if (!changed && stopped == appliedStop && MathF.Abs(lastPhase - elapsed) < 0.001f)
                    return;
                animator.Play(sample.Clip, 0, elapsed);
                animator.Update(0f);
            }
            else
                return;
            if (changed)
                TraceTransition("guest", sample, elapsed, stamp);
            if (stopped && (changed || !appliedStop))
                TraceTransition("guest", playback.Reference, elapsed, stamp);
            if (!stopped && playback.Reference.Stamp != lastCorrectionStamp && Math.Abs(playback.PhaseError) >= 0.05 && IsTraced())
            {
                lastCorrectionStamp = playback.Reference.Stamp;
                log.LogInfo($"Co-op guest animation correction id={hostId} instance={sample.Instance} "
                    + $"stamp={lastCorrectionStamp} phase={elapsed:F3} error={playback.PhaseError:F3}.");
            }
            appliedInstance = sample.Instance;
            appliedKind = sample.Kind;
            appliedClip = sample.Clip;
            appliedStop = stopped;
            lastPhase = elapsed;
            if (changed && logged.Add((asset, sample.Kind, sample.Clip)))
                log.LogInfo($"Co-op guest playing {asset} animation {(sample.Kind == Baked ? ((AnimationType)sample.Clip).ToString() : sample.Clip.ToString())}.");
        }
        catch (Exception error)
        {
            failed = true;
            Release();
            log.LogWarning($"Co-op guest could not present unit animation {sample.Clip}: {error.Message}");
        }
    }

    private bool ApplyBakedClip(AnimationType type, float elapsed)
    {
        if (!baked.GetAllAnimations().TryGetValue(type, out var data))
            return false;

        soundMarkers.Clear();
        bakedLoop = data.loop;
        markerDuration = bakedLoop ? data.GetAnimationSecondsDuration() : 0f;
        lastBakedFrame = Mathf.Max(0f, (data.animationFramesDuration - 1f) / Mathf.Max(1, UnifiedBakedAnimationData.AnimationsFPS));
        if (data.animationEvents != null)
            foreach (var marker in data.animationEvents)
                if (marker != null && marker.eventTime >= 0f
                    && marker.actionName is EntityAction.UnitFootsteps or EntityAction.UnitAttack or EntityAction.UnitAttack2
                        or EntityAction.UnitAttack3 or EntityAction.UnitPreAttack or EntityAction.UnitReload)
                    soundMarkers.Add((marker.eventTime, marker.actionName, marker.triggerEventEveryLoop));
        SetBakedMaterial(data, elapsed);
        if (blocks.Count == 0)
        {
            var visuals = baked._visualsContainer;
            foreach (var renderer in visuals.GetMainVisualRenderers())
            {
                var block = visuals.GetWorldEntityPropertyBlockCollection(renderer, false);
                if (block != null)
                    blocks.Add(block);
            }
        }
        if (blocks.Count == 0)
            return false;
        driven.Add(baked.Pointer);
        return true;
    }

    private void SetBakedMaterial(UnifiedBakedAnimationData data, float elapsed)
    {
        var previousTime = baked.animatorTime;
        var previousClip = baked.currentRunningAnimation;
        try
        {
            baked.animatorTime = elapsed;
            // The stock material callback reads the loop flag from this field.
            baked.currentRunningAnimation = data;
            baked.SetAnimationMaterialData(data);
        }
        finally
        {
            baked.currentRunningAnimation = previousClip;
            baked.animatorTime = previousTime;
        }
    }

    private void PresentSounds(float elapsed)
    {
        if (soundMarkers.Count == 0)
            return;
        if (elapsed < eventPhase)
            return;
        foreach (var (time, action, repeat) in soundMarkers)
        {
            var markerTime = time;
            if (repeat && markerDuration > 0.01f)
                markerTime += Mathf.Max(0f, Mathf.Floor((elapsed - markerTime) / markerDuration)) * markerDuration;
            if (markerTime > eventPhase && markerTime <= elapsed && elapsed - markerTime < 0.25f)
                CombatEffects.PlayEntitySound(entity, action, entity.transform.position);
        }
        eventPhase = elapsed;
    }

    private void SetIrisAnimation(AnimationType animation)
    {
        if (iris == null || irisFailed)
            return;
        try
        {
            iris.SetAnimation(animation);
        }
        catch (Exception error)
        {
            irisFailed = true;
            log.LogWarning($"Co-op guest Iris effect setup failed: {error.Message}");
        }
    }

    private void AdvanceIrisParticles()
    {
        if (irisParticles == null || irisFailed)
            return;
        try
        {
            foreach (var particles in irisParticles)
                CombatEffects.AdvanceParticles(particles);
        }
        catch (Exception error)
        {
            irisFailed = true;
            log.LogWarning($"Co-op guest Iris particle playback failed: {error.Message}");
        }
    }
}
