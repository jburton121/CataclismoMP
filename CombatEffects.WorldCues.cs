using DigitalSun.Castle;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
using CorrosivePulse = DigitalSun.Castle.CorrosiveShieldSkillController._SpecificLogicCoroutine_d__19;
using ShieldCast = DigitalSun.Castle.TheGirlShieldSkillLogic._DoShieldAtCoroutine_d__18;
using SummonCast = DigitalSun.Castle.TheGirlSummonSkillLogic._DoSummonAtCoroutine_d__22;
using TeleportCast = DigitalSun.Castle.CoreTeleportSkillLogic._DoTeleportAtCoroutine_d__23;
using TeleportArrival = DigitalSun.Castle.CoreTeleportSkillLogic._ApplyTeleport_d__24;

namespace CataclismoMP;

internal static partial class CombatEffects
{
    private static readonly Dictionary<IntPtr, (ParticleInstanceController Instance, float Expires)> pendingParticles = new();
    private static readonly Dictionary<string, ParticleInstanceController> particlePrefabs = new();
    private static readonly Dictionary<(string Kind, string Asset), GameObject> stockVisuals = new();
    private static int particleScope;
    private static bool loadedParticles;
    private sealed class ImpactSpawn(ParticleID id)
    {
        internal ParticleID Id { get; } = id;
        internal ParticleInstanceController Instance;
    }
    private static ImpactSpawn impactSpawn;

    private static void InstallWorldCues(Harmony harmony)
    {
        Observe(typeof(ParticleInstanceManager), nameof(ParticleInstanceManager.EmitGlobalParticleAt),
            [typeof(ParticleID), typeof(Vector3), typeof(int)], nameof(GlobalParticle));
        Observe(typeof(ParticleInstanceManager), nameof(ParticleInstanceManager.SpawnParticleInstance),
            [typeof(ParticleID), typeof(bool), typeof(Il2CppSystem.Action)], nameof(ParticleSpawned), postfix: true);
        Observe(typeof(ParticleInstanceManager), nameof(ParticleInstanceManager.SpawnWithoutEnablingParticleInstance),
            [typeof(ParticleID)], nameof(ParticleSpawned), postfix: true);
        Scoped(typeof(ImpactsSkillVisualController), nameof(ImpactsSkillVisualController.SpawnImpactParticles),
            nameof(BeginImpactSpawn), nameof(EndImpactSpawn), nameof(ImpactSpawned));
        Observe(typeof(ParticlesAttackerVisualController), nameof(ParticlesAttackerVisualController.PlayAttackVisual),
            [], nameof(AttackParticles));
        Scoped(typeof(TeleportCast), "MoveNext", nameof(TeleportPreparation), after: nameof(TeleportPrepared));
        Scoped(typeof(TeleportArrival), "MoveNext", nameof(TeleportArriving), after: nameof(TeleportArrived));
        Observe(typeof(ShieldCast), "MoveNext", [], nameof(ShieldPreparation));
        Observe(typeof(ShieldSkillController), nameof(ShieldSkillController.StartLogic),
            [], nameof(ShieldStarted), postfix: true);
        Scoped(typeof(SummonCast), "MoveNext", nameof(SummonSpawning), nameof(EndSummonScope), nameof(SummonSpawned));
        Observe(typeof(VisualEffectsManager), nameof(VisualEffectsManager.PlayKamikazeExplosionEffect),
            [typeof(Vector3)], nameof(Kamikaze));
        Observe(typeof(DraggingRayAttackerComponent), nameof(DraggingRayAttackerComponent.DraggingRayCoroutine),
            [typeof(Vector3), typeof(Vector3), typeof(Vector3)], nameof(DraggingRay));
        Observe(typeof(GiantAoERaysAttackerComponent), nameof(GiantAoERaysAttackerComponent.MakeAnticipationGizmoAppear),
            [typeof(Vector3), typeof(float), typeof(float), typeof(bool)], nameof(GiantWarning), postfix: true);
        Observe(typeof(GiantLineAnticipationController), nameof(GiantLineAnticipationController.StartAnticipationShow),
            [typeof(Vector3), typeof(Vector3)], nameof(GiantLineWarning));
        Observe(typeof(IrisDeathTeleport), nameof(IrisDeathTeleport.OnDeath), [], nameof(IrisDeath));
        Observe(typeof(EnemySpawnDeathComponent), nameof(EnemySpawnDeathComponent.StartSpawnDeath),
            [], nameof(SpawnDeath), postfix: true);

        Scoped(typeof(Projectile), nameof(Projectile.Impact));
        Scoped(typeof(AoEProjectile), nameof(AoEProjectile.Impact));
        Scoped(typeof(BallistaProjectile), nameof(BallistaProjectile.Impact));
        Scoped(typeof(GiantAoEProjectile), nameof(GiantAoEProjectile.Impact));
        Scoped(typeof(ExplosiveDeathComponent), nameof(ExplosiveDeathComponent.StartExplosiveDeath));
        Scoped(typeof(EnemySpawnDeathComponent), nameof(EnemySpawnDeathComponent.StartSpawnDeath));
        Scoped(typeof(ParticleBuildingDestructionAnimation), nameof(ParticleBuildingDestructionAnimation.PlayParticleSystems));
        Scoped(typeof(ParticleBuildingDestructionAnimation), nameof(ParticleBuildingDestructionAnimation.StartAnimation));
        Scoped(typeof(SparkDebuffController), nameof(SparkDebuffController.PlaySparkedParticles));
        Scoped(typeof(SparkDebuffController), nameof(SparkDebuffController.PlaySparkExplosionParticles));
        Scoped(typeof(EntityHealedVisualController), nameof(EntityHealedVisualController.TriggerParticles));
        Scoped(typeof(EntityHealedVisualController), nameof(EntityHealedVisualController.OnHealed),
            args: [typeof(WorldEntity), typeof(float)]);
        Scoped(typeof(ArmoredComponent), nameof(ArmoredComponent.RefreshVisualArmorState));
        Scoped(typeof(GiantAoERaysAttackerComponent), nameof(GiantAoERaysAttackerComponent.SpawOffensiveRayAttackVFX));
        Scoped(typeof(CorrosiveShieldSkillController), nameof(CorrosiveShieldSkillController.DoDamage), after: nameof(CorrosiveDamage));
        Scoped(typeof(CorrosivePulse), "MoveNext", nameof(BeforeCorrosivePulse), after: nameof(AfterCorrosivePulse));

        void Observe(Type type, string name, Type[] args, string callback, bool postfix = false)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(type, name, args);
                if (target == null || target.IsStatic)
                    throw new MissingMethodException(type.FullName, name);
                var method = new HarmonyMethod(typeof(CombatEffects), callback);
                harmony.Patch(target, prefix: postfix ? null : method, postfix: postfix ? method : null);
            }
            catch (Exception error)
            {
                Warn($"{type.Name}.{name}", error.Message);
            }
        }

        void Scoped(Type type, string name, string enter = nameof(EnterParticleScope),
            string leave = null, string after = null, Type[] args = null)
        {
            try
            {
                var target = type != null ? AccessTools.DeclaredMethod(type, name, args ?? Type.EmptyTypes) : null;
                if (target == null || target.IsStatic)
                    throw new MissingMethodException(type?.FullName, name);
                if (enter == nameof(EnterParticleScope))
                    leave = nameof(LeaveParticleScope);
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(CombatEffects), enter),
                    postfix: after == null ? null : new HarmonyMethod(typeof(CombatEffects), after),
                    finalizer: leave == null ? null : new HarmonyMethod(typeof(CombatEffects), leave));
            }
            catch (Exception error)
            {
                Warn($"particle scope {type?.Name}.{name}", error.Message);
            }
        }
    }

    private static void EnterParticleScope(out bool __state)
    {
        __state = IsHost;
        if (__state)
            particleScope++;
    }

    private static void LeaveParticleScope(bool __state)
    {
        if (__state && particleScope > 0)
            particleScope--;
    }

    private static void ClearWorldCues()
    {
        particleScope = 0;
        impactSpawn = null;
        loadedParticles = false;
        pendingParticles.Clear();
        particlePrefabs.Clear();
        stockVisuals.Clear();
    }

    private static void GlobalParticle(ParticleID __0, Vector3 __1, int __2)
    {
        if (particleScope > 0)
            SendParticle(__0, __1, Vector3.zero, Mathf.Clamp(__2, 1, 128));
    }

    private static void ParticleSpawned(ParticleID __0, ParticleInstanceController __result)
    {
        if (__result == null)
            return;
        if (impactSpawn != null && impactSpawn.Id == __0)
        {
            impactSpawn.Instance = __result;
            return;
        }
        if (particleScope <= 0 || pendingParticles.Count >= MaxVisuals)
            return;
        pendingParticles[__result.Pointer] = (__result, Time.realtimeSinceStartup + 0.5f);
    }

    internal static void PumpHost()
    {
        if (!IsHost || pendingParticles.Count == 0)
            return;
        var now = Time.realtimeSinceStartup;
        foreach (var (key, (particle, expires)) in pendingParticles.ToArray())
        {
            try
            {
                if (particle == null || expires <= now)
                    pendingParticles.Remove(key);
                else if (particle.ParticleSystem?.isPlaying == true)
                {
                    pendingParticles.Remove(key);
                    SendParticle(particle.id, particle.transform.position, particle.transform.eulerAngles);
                }
            }
            catch (Exception error)
            {
                pendingParticles.Remove(key);
                Warn("particle observation", error.Message);
            }
        }
    }

    private static void BeginImpactSpawn(ImpactsSkillVisualController __instance, out ImpactSpawn __state)
    {
        __state = impactSpawn;
        if (IsHost)
            impactSpawn = new ImpactSpawn(__instance.ParticleID);
    }

    private static void EndImpactSpawn(ImpactSpawn __state) => impactSpawn = __state;

    private static void ImpactSpawned(ImpactsSkillVisualController __instance)
    {
        if (impactSpawn?.Instance is not { } instance || instance == null || impactSpawn.Id == null)
            return;
        var ranges = (__instance.applyLifetimePerRange ? 1 : 0)
            | (__instance.applySpeedPerRange ? 2 : 0) | (__instance.applyStartSizePerRange ? 4 : 0);
        CaptureSpellParticle("impact", Key(impactSpawn.Id.name), instance.ParticleSystem, ranges);
    }

    private static void SendParticle(ParticleID id, Vector3 position, Vector3 rotation, int count = 0, bool reliable = false)
    {
        if (!IsHost || id == null)
            return;
        try
        {
            var cue = Send($"particle {Key(id.name)} {count} {PositionText(position)} {PositionText(rotation)}", reliable);
            if (trace && cue != 0)
                log.LogInfo($"Co-op host effect particle {cue} {id.name}.");
        }
        catch (Exception error)
        {
            Warn("particle capture", error.Message);
        }
    }

    private static void AttackParticles(ParticlesAttackerVisualController __instance)
    {
        if (!IsHost)
            return;
        try
        {
            var entity = __instance.GetComponentInParent<WorldEntity>();
            if (entity != null)
                Send($"attack {entity.GetUniqueID()} {Key(__instance.name)}");
        }
        catch (Exception error)
        {
            Warn("attack visuals capture", error.Message);
        }
    }

    private static void TeleportPreparation(TeleportCast __instance, out bool __state) =>
        __state = IsHost && __instance.__1__state == 1;

    private static void TeleportPrepared(TeleportCast __instance, bool __state)
    {
        if (__state)
            CaptureSpellParticle("teleport", "-", __instance.__4__this?.teleportParticleSystem);
    }

    private static void TeleportArriving(TeleportArrival __instance, out bool __state) =>
        __state = IsHost && __instance.__1__state == 0;

    private static void TeleportArrived(TeleportArrival __instance, bool __state)
    {
        if (__state)
            CaptureSpellParticle("teleport-arrival", "-", __instance.__4__this?.teleportedParticleSystem);
    }

    private static void SummonSpawning(SummonCast __instance, out (bool Scoped, bool Spawning) __state)
    {
        EnterParticleScope(out var scoped);
        __state = (scoped, scoped && __instance.__1__state == 2 && __instance.__4__this?._instanceController == null);
        SummonPreparation(__instance);
    }

    private static void EndSummonScope((bool Scoped, bool Spawning) __state) => LeaveParticleScope(__state.Scoped);

    private static void SummonSpawned(SummonCast __instance, (bool Scoped, bool Spawning) __state)
    {
        if (!__state.Spawning || __instance.__1__state != 3 || __instance.__4__this?._instanceController is not { } instance
            || instance == null || instance.id == null)
            return;
        pendingParticles.Remove(instance.Pointer);
        CaptureSpellParticle("summon", Key(instance.id.name), instance.ParticleSystem);
    }

    private static void CaptureSpellParticle(string kind, string asset, ParticleSystem particles, int ranges = 0)
    {
        if (particles == null)
            return;
        try
        {
            var transform = particles.transform;
            var main = particles.main;
            var life = main.startLifetime;
            var speed = main.startSpeed;
            var size = main.startSize;
            var min = new Vector3(life.constantMin, speed.constantMin, size.constantMin);
            var max = new Vector3(life.constantMax, speed.constantMax, size.constantMax);
            var duration = Mathf.Clamp(main.duration + Mathf.Max(0f, life.constantMax), 0.1f, 30f);
            var radius = kind == "teleport" ? particles.shape.radius : -1f;
            var cue = Send(FormattableString.Invariant(
                $"spell-particle {kind} {asset} {duration:R} {PositionText(transform.position)} {PositionText(transform.eulerAngles)} {PositionText(transform.lossyScale)} {ranges} {PositionText(min)} {PositionText(max)} {radius:R}"),
                reliable: true);
            if (trace && cue != 0)
                log.LogInfo($"Co-op host effect {kind} {cue} {asset} at {transform.position}.");
        }
        catch (Exception error)
        {
            Warn(kind + " spell particle capture", error.Message);
        }
    }

    private static void ShieldPreparation(ShieldCast __instance)
    {
        if (!IsHost || __instance.__1__state != 0)
            return;
        try
        {
            var skill = __instance.__4__this;
            if (skill == null || skill._timeManager == null || skill._theGirlShieldSkillLevelMasterData == null)
                return;
            var ticks = skill._timeManager.GetScaledGameTimeTicks();
            var duration = skill._ShieldCastSeconds;
            var side = skill._ShieldFullSideSize;
            CaptureStock("shield-pre", "-", skill.GetCenterSkillPosition(__instance.position),
                () => skill.preShieldVisualPrefab?.transform, duration,
                (ticks, ticks + TimeSpan.FromSeconds(duration).Ticks), new Vector3(side, skill._ShieldHeight, side));
        }
        catch (Exception error)
        {
            Warn("shield preparation", error.Message);
        }
    }

    private static void ShieldStarted(ShieldSkillController __instance)
    {
        if (!IsHost)
            return;
        try
        {
            var ticks = __instance._timeManager.GetScaledGameTimeTicks();
            var until = TimeSpan.FromSeconds(__instance._finishTime).Ticks;
            if (until > ticks)
            {
                var asset = Key(WithoutClone(__instance.name));
                CaptureStock("shield", asset, __instance._centerPosition, () => __instance.shieldRenderer?.transform,
                    __instance._shieldSkillDuration, (ticks, until));
                var line = __instance.TryCast<CorrosiveShieldSkillController>()?.lineParticles;
                if (line != null)
                    CaptureStock("shield-line", asset, line.transform.position, () => line.transform,
                        __instance._shieldSkillDuration, (ticks, until));
            }
        }
        catch (Exception error)
        {
            Warn("shield start", error.Message);
        }
    }

    private static void BeforeCorrosivePulse(CorrosivePulse __instance, out bool __state) =>
        __state = IsHost && __instance.__4__this is { } controller && controller != null && !controller.haveSpikeShown;

    private static void AfterCorrosivePulse(CorrosivePulse __instance, bool __state)
    {
        if (!__state)
            return;
        var controller = __instance.__4__this;
        if (controller == null || !controller.haveSpikeShown || controller.shieldSpikesRenderer == null)
            return;
        var source = controller.shieldSpikesRenderer.transform;
        var start = controller._timeManager.GetScaledGameTimeTicks();
        var duration = Mathf.Clamp(controller._ticksDelaySeconds, 0.1f, 30f);
        var end = Math.Min(TimeSpan.FromSeconds(controller._finishTime).Ticks, start + TimeSpan.FromSeconds(duration).Ticks);
        if (end > start)
            CaptureStock("shield-spikes", Key(WithoutClone(controller.name)), source.position,
                () => source, duration, (start, end));
    }

    private static void CorrosiveDamage(CorrosiveShieldSkillController __instance)
    {
        if (!IsHost)
            return;
        CaptureSpellParticle("corrosive", Key(WithoutClone(__instance.name)), CorrosiveDamageParticles(__instance));
    }

    private static void SummonPreparation(SummonCast __instance)
    {
        if (!IsHost || __instance.__1__state != 1)
            return;
        try
        {
            var skill = __instance.__4__this;
            if (skill != null && skill.preparationSpawnVFXPosition != null && skill._theGirlSummonSkillLevelMasterData != null)
                CaptureStock("summon-pre", "-", skill.preparationSpawnVFXPosition.position,
                    () => skill.summonPreparationVisualPrefab?.transform, skill._theGirlSummonSkillLevelMasterData.summonCastSeconds, reliable: true);
        }
        catch (Exception error)
        {
            Warn("summon preparation", error.Message);
        }
    }

    private static void Kamikaze(VisualEffectsManager __instance, Vector3 __0) =>
        CaptureStock("kamikaze", "-", __0, () => __instance.kamikazeDeathEffect?.transform, 3f);

    private static void IrisDeath(IrisDeathTeleport __instance)
    {
        if (IsHost)
            CaptureStock("iris-death", "-", __instance.transform.position,
                () => __instance.teleportParticles?.transform, 3f);
    }

    private static void SpawnDeath(EnemySpawnDeathComponent __instance)
    {
        if (IsHost && __instance.spawnParticles != null)
            CaptureStock("spawn-death", Key(WithoutClone(__instance.name)), __instance.spawnParticles.transform.position,
                () => __instance.spawnParticles.transform, 3f);
    }

    private static void GiantWarning(GiantAoERaysAttackerComponent __instance, Vector3 __0, float __1, float __2, bool __3)
    {
        if (IsHost && !__3 && __instance._myWorldEntity != null)
            CaptureStock("warning", __instance._myWorldEntity.GetUniqueID().ToString(System.Globalization.CultureInfo.InvariantCulture),
                __0, () => __instance._anticipationGizmoInstance?.transform, __2);
    }

    private static void CaptureStock(string kind, string asset, Vector3 position, Func<Transform> getSource, float duration,
        (long Start, long End)? gameTime = null, Vector3? scale = null, bool reliable = false)
    {
        if (!IsHost)
            return;
        try
        {
            var source = getSource();
            if (source == null)
                return;
            var type = gameTime == null ? "stock" : "timed-stock";
            var payload = FormattableString.Invariant(
                $"{type} {kind} {asset} {Mathf.Clamp(duration, 0.1f, 30f):F3} {PositionText(position)} {PositionText(source.eulerAngles)} {PositionText(scale ?? source.lossyScale)}");
            if (gameTime is { } time)
                payload += FormattableString.Invariant($" {time.Start} {time.End}");
            var cue = Send(payload, reliable: reliable || gameTime != null);
            if (trace && cue != 0)
                log.LogInfo($"Co-op host effect {kind} {cue}.");
        }
        catch (Exception error)
        {
            Warn(kind + " capture", error.Message);
        }
    }

    private static void DraggingRay(DraggingRayAttackerComponent __instance, Vector3 __0, Vector3 __1, Vector3 __2)
    {
        if (!IsHost)
            return;
        try
        {
            var entity = __instance._myWorldEntity;
            if (entity != null)
                Send(FormattableString.Invariant(
                    $"ray {entity.GetUniqueID()} {__instance.GetCurrentDraggingDuration():F3} {PositionText(__0)} {PositionText(__1)} {PositionText(__2)}"));
        }
        catch (Exception error)
        {
            Warn("dragging ray capture", error.Message);
        }
    }

    private static void GiantLineWarning(Vector3 __0, Vector3 __1)
    {
        if (IsHost)
            Send($"warning-line {PositionText(__0)} {PositionText(__1)}");
    }

    private static void ReceiveWorldCue(string[] parts)
    {
        switch (parts[4])
        {
            case "spell-particle":
                ReceiveSpellParticle(parts);
                return;
            case "particle" when parts.Length == 13 && SkirmishOrders.Integer(parts[6], out var count)
                && count is >= 0 and <= 128 && SkirmishOrders.TryPosition(parts, out var p, 7)
                && SkirmishOrders.TryPosition(parts, out var r, 10):
                if (parts[5].StartsWith("ParticleID_Blood_", StringComparison.Ordinal) && !BloodAllowed())
                    return;
                LoadParticlePrefabs();
                if (particlePrefabs.TryGetValue(parts[5], out var prefab) && prefab != null)
                {
                    if (PlayStockVisual(prefab.gameObject, p, Quaternion.Euler(r), prefab.transform.lossyScale, 4f, count) == null)
                        return;
                }
                else
                {
                    Warn("particle type " + parts[5], "Stock particle lookup failed.");
                    return;
                }
                break;
            case "attack" when parts.Length == 7 && SkirmishOrders.Integer(parts[5], out var actor):
                PlayReplicaAttackParticles(actor, parts[6]);
                break;
            case "stock" or "timed-stock" when parts.Length == (parts[4] == "stock" ? 17 : 19)
                && ReadDuration(parts[7], out var duration)
                && SkirmishOrders.TryPosition(parts, out var position, 8)
                && SkirmishOrders.TryPosition(parts, out var rotation, 11)
                && SkirmishOrders.TryPosition(parts, out var scale, 14) && scale.sqrMagnitude <= 65536f:
                (long Start, long End)? gameTime = null;
                if (parts[4] == "timed-stock")
                {
                    if (parts[5] is not ("shield" or "shield-pre" or "shield-spikes" or "shield-line")
                        || !SkirmishOrders.Counter(parts[17], out var start) || !SkirmishOrders.Counter(parts[18], out var end)
                        || end <= start || end <= displayedTicks || end - start > 600 * TimeSpan.TicksPerSecond)
                        return;
                    gameTime = (start, end);
                }
                var visual = GetStockVisual(parts[5], parts[6]);
                if (visual != null)
                {
                    var copy = PlayStockVisual(visual, position, Quaternion.Euler(rotation), scale, duration,
                        configure: parts[5] == "shield" ? HideSeparateShieldSpikes : null);
                    if (copy == null)
                        return;
                    if (gameTime is { } time)
                    {
                        copy.GameTime = time;
                        if (parts[5] is "shield" or "shield-spikes" && copy.Root.GetComponent<Renderer>() is { } renderer && renderer != null)
                        {
                            copy.ShieldRenderer = renderer;
                            copy.ShieldProperties = new MaterialPropertyBlock();
                            renderer.GetPropertyBlock(copy.ShieldProperties);
                            renderer.enabled = true;
                            PresentShieldVisual(copy, displayedTicks, time.Start);
                        }
                    }
                }
                else
                {
                    Warn("stock visual " + parts[5], "The effect asset is unavailable on this map.");
                    return;
                }
                break;
            case "ray" when parts.Length == 16 && SkirmishOrders.Integer(parts[5], out var source)
                && ReadDuration(parts[6], out var seconds) && SkirmishOrders.TryPosition(parts, out var origin, 7)
                && SkirmishOrders.TryPosition(parts, out var from, 10) && SkirmishOrders.TryPosition(parts, out var to, 13):
                PlayRay(source, seconds, origin, from, to);
                break;
            case "warning-line" when parts.Length == 11 && SkirmishOrders.TryPosition(parts, out var start, 5)
                && SkirmishOrders.TryPosition(parts, out var finish, 8):
                var line = FindStock<GiantLineAnticipationController>()?._lineRenderer;
                if (line != null)
                    PlayLine(line, 1.25f, start, finish, finish);
                break;
            default:
                return;
        }
        if (trace)
            log.LogInfo($"Co-op guest effect {parts[4]} {parts[3]} {parts[5]}{(parts[4] == "timed-stock" ? $" ends={parts[18]}" : "")}.");
    }

    private readonly record struct SpellParticleCue(string Kind, string Asset, float Duration, Vector3 Position,
        Vector3 Rotation, Vector3 Scale, int Ranges, Vector3 Min, Vector3 Max, float Radius);

    private static bool TryReadSpellParticle(string[] parts, out SpellParticleCue cue)
    {
        cue = default;
        if (parts.Length != 25 || parts[5] is not ("impact" or "summon" or "teleport" or "teleport-arrival" or "corrosive")
            || !ReadDuration(parts[7], out var duration) || !SkirmishOrders.TryPosition(parts, out var position, 8)
            || !SkirmishOrders.TryPosition(parts, out var rotation, 11)
            || !SkirmishOrders.TryPosition(parts, out var scale, 14) || scale.x * scale.x + scale.y * scale.y + scale.z * scale.z > 65536f
            || !SkirmishOrders.Integer(parts[17], out var ranges) || ranges is < 0 or > 7
            || !SkirmishOrders.TryPosition(parts, out var min, 18) || !SkirmishOrders.TryPosition(parts, out var max, 21)
            || !SkirmishOrders.Scalar(parts[24], out var radius) || radius is < -1f or > 256f)
            return false;
        cue = new SpellParticleCue(parts[5], parts[6], duration, position, rotation, scale, ranges, min, max, radius);
        return true;
    }

    private static void ReceiveSpellParticle(string[] parts)
    {
        if (!TryReadSpellParticle(parts, out var cue))
            return;

        GameObject source;
        if (cue.Kind is "impact" or "summon")
        {
            LoadParticlePrefabs();
            source = particlePrefabs.TryGetValue(cue.Asset, out var prefab) ? prefab?.ParticleSystem?.gameObject : null;
        }
        else
            source = GetStockVisual(cue.Kind, cue.Asset);
        if (source == null)
        {
            Warn(cue.Kind + " spell particle " + cue.Asset, "Stock asset lookup failed.");
            return;
        }

        var visual = PlayStockVisual(source, cue.Position, Quaternion.Euler(cue.Rotation), cue.Scale, cue.Duration, configure: Configure);
        if (visual == null)
            return;
        if (cue.Kind == "teleport" && FindStock<CoreTeleportSkillLogic>() is { } skill && skill != null)
            PlaySound(skill.eventReference, cue.Position);
        if (trace)
            log.LogInfo($"Co-op guest effect {cue.Kind} {parts[3]} {cue.Asset} at {cue.Position}, particle systems={visual.Particles.Length}.");

        void Configure(GameObject root)
        {
            var particles = root.GetComponent<ParticleSystem>();
            if (particles == null)
                return;
            // The pool controller enables the renderer on the host. Visual-only clones omit that controller.
            if (root.GetComponent<ParticleSystemRenderer>() is { } renderer && renderer != null)
                renderer.enabled = true;
            var main = particles.main;
            if ((cue.Ranges & 1) != 0) main.startLifetime = new ParticleSystem.MinMaxCurve(cue.Min.x, cue.Max.x);
            if ((cue.Ranges & 2) != 0) main.startSpeed = new ParticleSystem.MinMaxCurve(cue.Min.y, cue.Max.y);
            if ((cue.Ranges & 4) != 0) main.startSize = new ParticleSystem.MinMaxCurve(cue.Min.z, cue.Max.z);
            if (cue.Radius >= 0f)
            {
                var shape = particles.shape;
                shape.radius = cue.Radius;
            }
        }
    }

    private static void PresentShieldVisual(Visual visual, long ticks, long start)
    {
        var elapsed = (float)((ticks - start) / (double)TimeSpan.TicksPerSecond);
        visual.ShieldProperties.SetFloat(ShieldSkillController.LastStartTimeId, Time.timeSinceLevelLoad - Mathf.Max(0f, elapsed));
        visual.ShieldProperties.SetFloat(ShieldSkillController.LastEndTimeId, -1f);
        visual.ShieldRenderer.SetPropertyBlock(visual.ShieldProperties);
    }

    private static bool ReadDuration(string value, out float seconds) =>
        SkirmishOrders.Scalar(value, out seconds) && seconds is >= 0.05f and <= 30f;

    private static void LoadParticlePrefabs()
    {
        if (loadedParticles)
            return;
        var manager = Object.FindFirstObjectByType<ParticleInstanceManager>();
        if (manager?.particleReferences == null)
            return;
        foreach (var reference in manager.particleReferences)
            if (reference?.id != null && reference.prefabReference != null)
                particlePrefabs.TryAdd(Key(reference.id.name), reference.prefabReference);
        loadedParticles = true;
    }

    private static GameObject GetStockVisual(string kind, string asset)
    {
        if (kind == "warning")
        {
            if (!SkirmishOrders.Integer(asset, out var id))
                return null;
            return SkirmishWorld.FindReplica(id)?.GetComponentInChildren<GiantAoERaysAttackerComponent>(true)
                ?._anticipationGizmoInstance?.gameObject;
        }
        if (stockVisuals.TryGetValue((kind, asset), out var cached) && cached != null)
            return cached;
        var source = kind switch
        {
            "kamikaze" => FindStock<VisualEffectsManager>()?.kamikazeDeathEffect?.gameObject,
            "teleport" => FindStock<CoreTeleportSkillLogic>()?.teleportParticleSystem?.gameObject,
            "teleport-arrival" => FindStock<CoreTeleportSkillLogic>()?.teleportedParticleSystem?.gameObject,
            "corrosive" => CorrosiveDamageParticles(FindCorrosiveShield(asset))?.gameObject,
            "shield-line" => FindCorrosiveShield(asset)?.lineParticles?.gameObject,
            "shield-spikes" => FindCorrosiveShield(asset)?.shieldSpikesRenderer?.gameObject,
            "shield-pre" => FindStock<TheGirlShieldSkillLogic>()?.preShieldVisualPrefab,
            "summon-pre" => FindStock<TheGirlSummonSkillLogic>()?.summonPreparationVisualPrefab,
            "iris-death" => FindStock<IrisDeathTeleport>()?.teleportParticles?.gameObject,
            "spawn-death" => Resources.FindObjectsOfTypeAll<EnemySpawnDeathComponent>()
                .FirstOrDefault(item => item != null && Key(WithoutClone(item.name)) == asset)?.spawnParticles?.gameObject,
            "shield" => Resources.FindObjectsOfTypeAll<ShieldSkillController>()
                .FirstOrDefault(item => item != null && Key(WithoutClone(item.name)) == asset)?.shieldRenderer?.gameObject,
            _ => null
        };
        if (source != null)
            stockVisuals[(kind, asset)] = source;
        return source;
    }

    private static CorrosiveShieldSkillController FindCorrosiveShield(string asset) =>
        Resources.FindObjectsOfTypeAll<CorrosiveShieldSkillController>()
            .FirstOrDefault(item => item != null && Key(WithoutClone(item.name)) == asset);

    private static ParticleSystem CorrosiveDamageParticles(CorrosiveShieldSkillController controller)
    {
        var particles = controller?.damageParticles;
        return particles != null && particles.Count > 0 ? particles[0] : null;
    }

    private static void HideSeparateShieldSpikes(GameObject root)
    {
        foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            if (renderer != null && renderer.name == "ShieldSkillSpikes")
                renderer.enabled = false;
    }

    private static T FindStock<T>() where T : Component =>
        Object.FindFirstObjectByType<T>() ?? Resources.FindObjectsOfTypeAll<T>().FirstOrDefault(item => item != null);

    private static string WithoutClone(string name) =>
        name.EndsWith("(Clone)", StringComparison.Ordinal) ? name[..^7] : name;

    private static void PlayReplicaAttackParticles(int id, string name)
    {
        var entity = SkirmishWorld.FindReplica(id);
        if (entity == null || !entity.AreVisualsEnabled())
            return;
        foreach (var controller in entity.GetComponentsInChildren<ParticlesAttackerVisualController>(true))
        {
            if (controller == null || Key(controller.name) != name || controller.myParticleSystem == null)
                continue;
            var source = controller.myParticleSystem.transform;
            PlayStockVisual(source.gameObject, source.position, source.rotation, source.lossyScale, 1.25f);
            return;
        }
    }

    private static Visual PlayStockVisual(GameObject source, Vector3 position, Quaternion rotation, Vector3 scale,
        float duration, int count = 0, Action<GameObject> configure = null)
    {
        if (visuals.Count >= MaxVisuals)
            return null;
        var root = CloneVisual(source, position, rotation, scale);
        if (root == null)
            return null;
        var visual = new Visual(root, Time.realtimeSinceStartup, duration);
        try
        {
            configure?.Invoke(root);
            Activate(visual);
            if (count > 0)
                foreach (var particles in visual.Particles)
                {
                    particles.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    particles.Emit(count);
                    particles.Pause(false);
                }
            visuals.Add(visual);
            return visual;
        }
        catch
        {
            Discard(visual);
            throw;
        }
    }

    private static void PlayRay(int id, float duration, Vector3 origin, Vector3 from, Vector3 to)
    {
        var entity = SkirmishWorld.FindReplica(id);
        var renderer = entity?.GetComponentInChildren<DraggingRayAttackerComponent>(true)?.rayLineRenderer;
        if (renderer == null || !entity.AreVisualsEnabled())
            return;
        PlayLine(renderer, duration, origin, from, to);
    }

    private static void PlayLine(LineRenderer renderer, float duration, Vector3 origin, Vector3 from, Vector3 to)
    {
        var visual = PlayStockVisual(renderer.gameObject, origin, Quaternion.identity, renderer.transform.lossyScale, duration);
        if (visual?.Root == null)
            return;
        var beam = visual.Root.GetComponent<LineRenderer>();
        if (beam == null)
            return;
        beam.enabled = true;
        beam.useWorldSpace = true;
        beam.positionCount = 2;
        beam.SetPosition(0, origin);
        beam.SetPosition(1, from);
        visual.Beam = beam;
        visual.Duration = duration;
        visual.Path = [origin, from, to];
    }
}
