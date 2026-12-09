using BepInEx.Logging;
using DigitalSun.Castle;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class CombatEffects
{
    private const int MaxVisuals = 128;
    private const int MaxPathPoints = 8;
    private const int ReceiveWindow = 1024;
    private static readonly Dictionary<IntPtr, HostShot> hostShots = new();
    private static readonly Dictionary<int, Visual> flights = new();
    private static readonly Dictionary<int, Vector3> earlyImpacts = new();
    private static readonly List<Visual> visuals = new();
    private static readonly Dictionary<string, Projectile> projectiles = new();
    private static readonly HashSet<int> seen = new();
    private static readonly HashSet<int> queuedEffects = new();
    private static readonly PriorityQueue<string[], (long Stamp, int Id)> pendingEffects = new();
    private static readonly HashSet<string> warnings = new();
    private static ManualLogSource log;
    private static bool trace;
    private static SteamLobby connection;
    private static string match;
    private static bool guest;
    private static int localCue;
    private static int latestCue;
    private static int sendFrame;
    private static int sentThisFrame;
    private static int sentThisSecond;
    private static float nextCueBudget;
    private static bool loadedProjectiles;
    private static GameObject staging;
    private static OtherSettingsGlobalManager otherSettings;
    private static float nextHostCleanup;
    private static long displayedTicks;

    internal enum DeathKind { None, Unit, Structure, Collapse, Dismissal }

    internal readonly record struct DeathPose(DeathKind Kind, AnimationType Clip, float X, float Y, float Z, float Facing);

    private readonly record struct HostShot(int Id, float Expires, bool Missed = false);

    internal sealed class Visual(GameObject root, float started, float life)
    {
        internal readonly GameObject Root = root;
        internal readonly float Started = started;
        internal float Expires = started + life;
        internal (long Start, long End)? GameTime;
        internal Renderer ShieldRenderer;
        internal MaterialPropertyBlock ShieldProperties;
        internal int ProjectileId;
        internal Vector3[] Path;
        internal float[] Distances;
        internal float Duration;
        internal long FlightStart;
        internal EventReference Impact;
        internal EventInstance Travel;
        internal bool Flying;
        internal bool Falling;
        internal float DeathDuration;
        internal float LastDeathFrame;
        internal float CorpseHold;
        internal float CorpseFade;
        internal AnimationClip Clip;
        internal List<(Renderer Renderer, MaterialPropertyBlock Block, int Index)> DeathBlocks;
        internal PuddleVisual Puddle;
        internal string DeathAsset;
        internal EntityType EntityType;
        internal CastleSoundManager SoundManager;
        internal EntityAction DeathSound;
        internal UnityEngine.VFX.VisualEffect[] Graphs;
        internal ParticleSystem[] Particles;
        internal LineRenderer Beam;
    }

    internal sealed class PuddleVisual
    {
        internal Transform Mesh;
        internal Renderer Renderer;
        internal MaterialPropertyBlock Material;
        internal Vector3 FullScale;
        internal AnimationCurve GrowCurve;
        internal AnimationCurve FadeCurve;
        internal AnimationCurve BloodCurve;
        internal float Delay;
        internal float GrowSeconds;
        internal float BloodSeconds;
        internal bool BloodiesBody;
    }

    internal static void Install(Harmony harmony, ManualLogSource logger, bool tracing)
    {
        log = logger;
        trace = tracing;
        Patch(typeof(Projectile), nameof(Projectile.DoThrow), [], nameof(ProjectileLaunched), postfix: true);
        Patch(typeof(Projectile), nameof(Projectile.DelayedReturnToPool), [], nameof(ProjectileFinished));
        Patch(typeof(Projectile), nameof(Projectile.TriggerMiss), [typeof(WorldEntity)], nameof(ProjectileMissed));
        Patch(typeof(WorldEntity), nameof(WorldEntity.Kill),
            [typeof(bool), typeof(bool), typeof(AttackInfo)], nameof(EntityKilled));
        Patch(typeof(UnitCorpseComponent), nameof(UnitCorpseComponent.OnUnitDeath),
            [typeof(WorldEntity), typeof(AttackInfo)], nameof(UnitDied));
        Patch(typeof(BuildingDestructionComponent), nameof(BuildingDestructionComponent.OnWorldEntityDeathTriggered),
            [typeof(WorldEntity), typeof(AttackInfo)], nameof(StructureDied));
        Patch(typeof(BuildingDestructionComponent), nameof(BuildingDestructionComponent.OnStressDeathTriggered),
            [typeof(DiscreteEntity)], nameof(StructureCollapsed));
        Patch(typeof(GiantEnemyEntityMind), nameof(GiantEnemyEntityMind.OnDeath),
            [typeof(WorldEntity), typeof(AttackInfo)], nameof(UnitDied));
        InstallWorldCues(harmony);
        log.LogInfo($"Co-op combat effects ready (protocol {Plugin.NetworkProtocol}).");

        void Patch(Type type, string name, Type[] args, string callback, bool postfix = false)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                throw new MissingMethodException(type.FullName, name);
            var patch = new HarmonyMethod(typeof(CombatEffects), callback);
            harmony.Patch(method, prefix: postfix ? null : patch, postfix: postfix ? patch : null);
        }
    }

    internal static void Begin(string id, SteamLobby lobby, bool isGuest)
    {
        match = id;
        connection = lobby;
        guest = isGuest;
    }

    internal static void End()
    {
        match = null;
        connection = null;
        hostShots.Clear();
        flights.Clear();
        earlyImpacts.Clear();
        seen.Clear();
        pendingEffects.Clear();
        queuedEffects.Clear();
        warnings.Clear();
        projectiles.Clear();
        loadedProjectiles = false;
        localCue = latestCue = sendFrame = sentThisFrame = 0;
        sentThisSecond = 0;
        nextCueBudget = 0f;
        nextHostCleanup = 0f;
        displayedTicks = 0;
        foreach (var visual in visuals)
            Discard(visual);
        visuals.Clear();
        if (staging != null)
            Object.Destroy(staging);
        staging = null;
        otherSettings = null;
        ClearWorldCues();
    }

    private static bool IsHost => match != null && !guest && SkirmishSync.HostCanPublish;

    private static void UnitDied(WorldEntity __0) => CaptureDeath(__0, DeathKind.Unit);

    private static void EntityKilled(WorldEntity __instance, bool __0, bool __1)
    {
        if (!IsHost || __0 || !__1)
            return;
        try
        {
            if (__instance.IsAlive())
                CaptureDeath(__instance, __instance.TryCast<UnitEntity>() != null ? DeathKind.Unit : DeathKind.Structure);
        }
        catch (Exception error)
        {
            Warn("kill observation", error.Message);
        }
    }

    private static void StructureDied(WorldEntity __0) => CaptureDeath(__0, DeathKind.Structure);

    private static void StructureCollapsed(DiscreteEntity __0) => CaptureDeath(__0, DeathKind.Collapse);

    private static void CaptureDeath(WorldEntity entity, DeathKind kind)
    {
        if (!IsHost)
            return;
        try
        {
            SkirmishWorld.MarkDeath(entity, kind);
        }
        catch (Exception error)
        {
            Warn("death capture", error.Message);
        }
    }

    private static void ProjectileLaunched(Projectile __instance)
    {
        if (!IsHost || !connection.HasCompatiblePeer)
            return;
        try
        {
            var now = Time.realtimeSinceStartup;
            if (now >= nextHostCleanup)
            {
                nextHostCleanup = now + 2f;
                foreach (var shot in hostShots.Where(entry => entry.Value.Expires <= now).ToArray())
                    hostShots.Remove(shot.Key);
            }
            var points = __instance.GetTravelPositions();
            var name = __instance.projectileType?.name;
            var speed = __instance.GetTravelSpeed();
            if (name == null || points == null || points.Count < 2 || !float.IsFinite(speed) || speed <= 0f)
                return;
            var count = Mathf.Min(MaxPathPoints, points.Count);
            var path = new string[count];
            for (var i = 0; i < count; i++)
            {
                var point = points[i * (points.Count - 1) / (count - 1)];
                path[i] = PositionText(point);
            }
            var id = Send(FormattableString.Invariant($"shot {Key(name)} {speed:F3} {string.Join(' ', path)}"));
            if (id == 0)
                return;
            hostShots[__instance.Pointer] = new HostShot(id, now + 15f);
            if (trace)
                log.LogInfo($"Co-op host effect launch {id} {name} points={count}.");
        }
        catch (Exception error)
        {
            Warn("projectile capture", error.Message);
        }
    }

    private static void ProjectileFinished(Projectile __instance)
    {
        if (!IsHost || !hostShots.Remove(__instance.Pointer, out var shot))
            return;
        try
        {
            var position = __instance.transform.position;
            var outcome = shot.Missed ? "miss" : "impact";
            if (Send($"{outcome} {shot.Id} {PositionText(position)}") != 0 && trace)
                log.LogInfo($"Co-op host effect {outcome} {shot.Id}.");
        }
        catch (Exception error)
        {
            Warn("projectile impact capture", error.Message);
        }
    }

    private static void ProjectileMissed(Projectile __instance)
    {
        if (IsHost && hostShots.TryGetValue(__instance.Pointer, out var shot))
            hostShots[__instance.Pointer] = shot with { Missed = true };
    }

    private static int Send(string payload, bool reliable = false)
    {
        var frame = Time.frameCount;
        if (frame != sendFrame)
        {
            sentThisFrame = 0;
            sendFrame = frame;
        }
        var now = Time.realtimeSinceStartup;
        if (now >= nextCueBudget)
        {
            nextCueBudget = now + 1f;
            sentThisSecond = 0;
        }
        if ((!reliable && (sentThisFrame >= 32 || sentThisSecond >= 160)) || payload.Length > 450)
            return 0;
        sentThisFrame++;
        sentThisSecond++;
        var id = ++localCue;
        var message = $"match fx {match} {id} {payload} {SkirmishWorld.Timestamp}";
        return message.Length <= 512 && connection.Send(message, reliable) ? id : 0;
    }

    internal static void QueueEffect(string[] parts, long stamp)
    {
        if (!guest || parts.Length < 6 || pendingEffects.Count >= 512
            || !SkirmishOrders.Integer(parts[3], out var id) || id <= 0
            || seen.Contains(id) || !queuedEffects.Add(id))
            return;
        pendingEffects.Enqueue(parts, (stamp, id));
    }

    internal static void Receive(string[] parts)
    {
        if (!guest || parts.Length < 6 || !SkirmishOrders.Integer(parts[3], out var cue)
            || cue <= 0 || cue <= latestCue - ReceiveWindow || !seen.Add(cue))
            return;
        latestCue = Math.Max(latestCue, cue);
        if (seen.Count > ReceiveWindow)
            seen.RemoveWhere(id => id <= latestCue - ReceiveWindow);
        try
        {
            switch (parts[4])
            {
                case "shot":
                    ReceiveShot(cue, parts);
                    break;
                case "impact" or "miss" when parts.Length == 9 && SkirmishOrders.Integer(parts[5], out var id)
                    && id > 0 && id < cue && cue - id <= ReceiveWindow
                    && SkirmishOrders.TryPosition(parts, out var position, 6):
                    if (flights.TryGetValue(id, out var flight))
                        FinishFlight(flight, position);
                    else if (earlyImpacts.Count < MaxVisuals && !seen.Contains(id))
                        earlyImpacts.TryAdd(id, position);
                    if (trace)
                        log.LogInfo($"Co-op guest effect {parts[4]} {id}.");
                    break;
                default:
                    ReceiveWorldCue(parts);
                    break;
            }
        }
        catch (Exception error)
        {
            Warn(parts[4], error.Message);
        }
    }

    private static void ReceiveShot(int id, string[] parts)
    {
        if (parts.Length is < 13 or > 31 || (parts.Length - 7) % 3 != 0
            || !SkirmishOrders.Scalar(parts[6], out var speed) || speed is < 0.01f or > 4096f
            || visuals.Count >= MaxVisuals)
            return;
        var path = new Vector3[(parts.Length - 7) / 3];
        var distances = new float[path.Length];
        for (var i = 0; i < path.Length; i++)
        {
            if (!SkirmishOrders.TryPosition(parts, out path[i], 7 + 3 * i))
                return;
            if (i > 0)
                distances[i] = distances[i - 1] + Vector3.Distance(path[i - 1], path[i]);
        }
        LoadProjectilePrefabs();
        if (!projectiles.TryGetValue(parts[5], out var prefab) || prefab == null)
        {
            Warn("projectile type " + parts[5], "Stock prefab lookup failed.");
            return;
        }

        var duration = Mathf.Clamp(distances[^1] / speed, 0.06f, 10f);
        var now = Time.realtimeSinceStartup;
        var sound = prefab.GetComponentInChildren<ProjectileSoundController>(true);
        var root = CloneVisual(prefab.gameObject, path[0], FacingAlong(path[1] - path[0]), prefab.transform.lossyScale);
        if (root == null)
            return;
        var visual = new Visual(root, now, duration + 1f)
        {
            ProjectileId = id,
            Path = path,
            Distances = distances,
            Duration = duration,
            FlightStart = displayedTicks,
            Flying = true
        };
        visuals.Add(visual);
        flights.Add(id, visual);
        Activate(visual);
        if (sound != null)
        {
            visual.Impact = sound.impactSoundEventReference;
            PlaySound(sound.shootSoundEventReference, path[0]);
            var travel = sound.travelSoundEventReference;
            if (!travel.IsNull)
            {
                visual.Travel = RuntimeManager.CreateInstance(travel);
                if (visual.Travel.isValid())
                {
                    visual.Travel.set3DAttributes(RuntimeUtils.To3DAttributes(path[0]));
                    visual.Travel.start();
                }
            }
        }
        if (earlyImpacts.Remove(id, out var impact))
        {
            // shortcut: hold an out-of-order impact until the minimum visible flight ends.
            path[^1] = impact;
            distances[^1] = distances[^2] + Vector3.Distance(path[^2], impact);
        }
        if (trace)
            log.LogInfo($"Co-op guest effect launch {id} {parts[5]} points={path.Length} duration={duration:F2}.");
    }

    private static void LoadProjectilePrefabs()
    {
        if (loadedProjectiles)
            return;
        var manager = Object.FindFirstObjectByType<ProjectilePoolManager>();
        var stock = manager?.initializationData?.projectileTypePrefabDictionary;
        if (stock == null)
            return;
        foreach (var type in stock.Keys)
            if (type != null && stock.TryGetValue(type, out var prefab) && prefab != null)
                projectiles.TryAdd(Key(type.name), prefab);
        loadedProjectiles = true;
    }

    internal static bool TryRemoval(string value, out int id, out DeathPose death)
    {
        death = default;
        if (!value.Contains(','))
            return SkirmishOrders.Integer(value, out id) && id >= 0;
        var parts = value.Split(',');
        if (!SkirmishOrders.Integer(parts[0], out id) || id < 0)
            return false;
        if (parts.Length == 2 && parts[1] == "dismissed")
            death = default(DeathPose) with { Kind = DeathKind.Dismissal };
        else if (parts.Length == 7 && SkirmishOrders.Integer(parts[1], out var kind)
            && kind is >= (int)DeathKind.Unit and <= (int)DeathKind.Collapse
            && SkirmishOrders.Integer(parts[2], out var clip)
            && SkirmishOrders.Coordinate(parts[3], out var x) && SkirmishOrders.Coordinate(parts[4], out var y)
            && SkirmishOrders.Coordinate(parts[5], out var z)
            && SkirmishOrders.Scalar(parts[6], out var facing) && facing is >= -360f and <= 360f)
            death = new DeathPose((DeathKind)kind, (AnimationType)clip, x, y, z, facing);
        return true;
    }

    internal static Visual CreateDeathVisual(int id, WorldEntity entity, UnitAnimation animation, DeathPose pose)
    {
        if (pose.Kind is DeathKind.None or DeathKind.Dismissal || visuals.Count >= MaxVisuals || !entity.AreVisualsEnabled())
            return null;
        GameObject root = null;
        try
        {
            var body = animation?.BakedVisuals ?? entity.visualsContainer;
            var visualRoot = body?.gameObject;
            if (visualRoot == null)
                return null;
            var corpse = pose.Kind == DeathKind.Unit ? entity.GetComponentInChildren<UnitCorpseComponent>(true) : null;
            var baked = animation?.FindBakedDeath(UnitAnimation.IsDeathClip(pose.Clip) ? pose.Clip : AnimationType.Death01);
            var unityClip = baked == null ? animation?.FindUnityDeathClip() : null;
            if (unityClip != null)
                visualRoot = entity.GetComponentInChildren<Animator>(true)?.gameObject ?? visualRoot;
            var rotation = Quaternion.Euler(0f, pose.Facing, 0f);
            var rotateToPose = rotation * Quaternion.Inverse(entity.transform.rotation);
            var offset = visualRoot.transform.position - entity.transform.position;
            var position = new Vector3(pose.X, pose.Y, pose.Z);
            root = CloneVisual(visualRoot, position + rotateToPose * offset,
                rotateToPose * visualRoot.transform.rotation, visualRoot.transform.lossyScale, corpseCopy: true);
            if (root == null)
                return null;
            var duration = Mathf.Clamp(baked?.GetAnimationSecondsDuration() ?? unityClip?.length ?? 0f, 0f, 30f);
            var hold = pose.Kind == DeathKind.Unit ? duration + Mathf.Clamp(corpse?.GetCorpseDuration() ?? 5f, 0f, 60f) : 1.4f;
            var fade = pose.Kind == DeathKind.Unit ? Mathf.Clamp(corpse?.GetDissolveCorpseDuration() ?? 0.7f, 0.1f, 15f) : 0f;
            var visual = new Visual(root, Time.realtimeSinceStartup, hold + fade)
            {
                DeathDuration = duration,
                LastDeathFrame = baked != null && UnifiedBakedAnimationData.AnimationsFPS > 0
                    ? Mathf.Max(0f, (baked.animationFramesDuration - 1f) / UnifiedBakedAnimationData.AnimationsFPS) : -1f,
                CorpseHold = hold,
                CorpseFade = fade,
                Clip = unityClip,
                Falling = pose.Kind is DeathKind.Structure or DeathKind.Collapse,
                DeathAsset = entity.GetEntityType()?.name ?? "unknown",
                EntityType = entity.GetEntityType(),
                SoundManager = entity._soundManager,
                DeathSound = pose.Kind == DeathKind.Unit ? EntityAction.UnitDamageDeath
                    : pose.Kind == DeathKind.Collapse ? EntityAction.PieceEndFall : EntityAction.PieceDamageDeath
            };
            if (pose.Kind == DeathKind.Unit)
            {
                CopyDeathBlocks(visual, visualRoot, body, baked);
                if (BloodAllowed())
                    visual.Puddle = CreatePuddle(entity, corpse, root.transform, position, rotateToPose);
            }
            return visual;
        }
        catch (Exception error)
        {
            if (root != null)
                Object.Destroy(root);
            Warn("death visual", $"host id={id}: {error.Message}");
            return null;
        }
    }

    private static void CopyDeathBlocks(Visual visual, GameObject source, PropertyBlocksVisualsContainer body,
        UnifiedBakedAnimationData baked)
    {
        var originals = source.GetComponentsInChildren<Renderer>(true);
        var clones = visual.Root.GetComponentsInChildren<Renderer>(true);
        if (originals.Length != clones.Length)
            return;
        var main = new HashSet<IntPtr>();
        foreach (var renderer in body.GetMainVisualRenderers())
            if (renderer != null)
                main.Add(renderer.Pointer);
        var outline = new HashSet<IntPtr>();
        if (body._outlineSelectionRenderers != null)
            foreach (var renderer in body._outlineSelectionRenderers)
                if (renderer != null)
                    outline.Add(renderer.Pointer);
        visual.DeathBlocks = new();
        for (var i = 0; i < originals.Length; i++)
        {
            var from = originals[i];
            var to = clones[i];
            if (outline.Contains(from.Pointer) && !main.Contains(from.Pointer))
                to.enabled = false;
            if (!main.Contains(from.Pointer))
                continue;
            var materials = from.sharedMaterials;
            for (var j = 0; j < materials.Length; j++)
            {
                var block = new MaterialPropertyBlock();
                from.GetPropertyBlock(block, j);
                if (block.isEmpty)
                    from.GetPropertyBlock(block);
                if (baked != null)
                {
                    block.SetFloat(BakedCastleAnimatorComponent.AnimationStartIndexId, baked.startAnimationIndex);
                    block.SetFloat(BakedCastleAnimatorComponent.AnimationLength, baked.animationFramesDuration);
                    block.SetFloat(BakedCastleAnimatorComponent.AnimationIsLoop, 0f);
                }
                visual.DeathBlocks.Add((to, block, j));
            }
        }
    }

    private static PuddleVisual CreatePuddle(WorldEntity entity, UnitCorpseComponent corpse, Transform root,
        Vector3 position, Quaternion rotateToPose)
    {
        var blood = entity.GetComponentInChildren<BloodPuddle>(true);
        if (blood == null && corpse?.gameObjectsToTransfer != null)
        {
            foreach (var visual in corpse.gameObjectsToTransfer)
            {
                blood = visual?.GetComponentInChildren<BloodPuddle>(true);
                if (blood != null)
                    break;
            }
        }
        if (blood == null)
            return null;
        var puddle = new PuddleVisual
        {
            GrowCurve = blood.puddleGrowCurve,
            FadeCurve = blood.puddleDissolveCurve,
            BloodCurve = blood.bloodGrowCurve,
            Delay = Mathf.Max(0f, blood.puddleGrowDelay),
            GrowSeconds = Mathf.Max(0.01f, blood.puddleGrowDuration),
            BloodSeconds = Mathf.Max(0.01f, blood.bloodGrowDuration),
            BloodiesBody = blood.enableBloodyCorpse
        };
        var source = blood.puddle;
        if (source == null || blood.puddleRenderer == null || blood.puddleSize <= 0f)
            return puddle;
        GameObject copy = null;
        try
        {
            var scale = Vector3.Scale(new Vector3(blood.puddleSize, source.localScale.y, blood.puddleSize),
                source.parent != null ? source.parent.lossyScale : Vector3.one);
            var originals = source.GetComponentsInChildren<Renderer>(true);
            var sourceRendererIndex = -1;
            for (var i = 0; i < originals.Length; i++)
                if (originals[i].Pointer == blood.puddleRenderer.Pointer)
                {
                    sourceRendererIndex = i;
                    break;
                }
            if (sourceRendererIndex < 0)
            {
                source = blood.puddleRenderer.transform;
                sourceRendererIndex = 0;
            }
            copy = CloneVisual(source.gameObject, position + rotateToPose * (source.position - entity.transform.position),
                rotateToPose * source.rotation, scale);
            copy.transform.SetParent(root, true);
            copy.SetActive(true);
            var renderer = copy.GetComponentsInChildren<Renderer>(true)[sourceRendererIndex];
            renderer.enabled = true;
            renderer.forceRenderingOff = false;
            var block = new MaterialPropertyBlock();
            blood.puddleRenderer.GetPropertyBlock(block);
            puddle.Mesh = copy.transform;
            puddle.Renderer = renderer;
            puddle.Material = block;
            puddle.FullScale = copy.transform.localScale;
            SetPuddle(puddle, 0f, 0f);
        }
        catch (Exception error)
        {
            if (copy != null)
                Object.Destroy(copy);
            puddle.Renderer = null;
            Warn("corpse puddle", error.Message);
        }
        return puddle;
    }

    internal static void ShowDeathVisual(int id, string type, Visual visual)
    {
        if (visual == null)
            return;
        visuals.Add(visual);
        try
        {
            Activate(visual);
            PresentDeath(visual, 0f);
            PlayEntitySound(visual.SoundManager, visual.EntityType, visual.DeathSound, visual.Root.transform.position);
            if (trace)
                log.LogInfo($"Co-op guest effect death {id} {type} duration={visual.DeathDuration:F2}. "
                    + $"bodyBlocks={visual.DeathBlocks?.Count ?? 0} puddle={visual.Puddle?.Renderer != null} "
                    + $"bloodied={visual.Puddle?.BloodiesBody == true} hold={visual.CorpseHold:F2} fade={visual.CorpseFade:F2}.");
        }
        catch (Exception error)
        {
            visuals.Remove(visual);
            Discard(visual);
            Warn("activate death visual", error.Message);
        }
    }

    private static bool BloodAllowed()
    {
        if (otherSettings == null)
            otherSettings = Object.FindFirstObjectByType<OtherSettingsGlobalManager>()
                ?? Object.FindFirstObjectByType<OtherSettingsGlobalManager>(FindObjectsInactive.Include);
        return otherSettings != null && !otherSettings.BloodDisabled;
    }

    internal static void AdvanceParticles(ParticleSystem particles)
    {
        if (particles != null && particles.gameObject.activeInHierarchy && (!particles.isStopped || particles.particleCount > 0))
            particles.Simulate(Mathf.Min(0.05f, Time.unscaledDeltaTime), false, false, false);
    }

    private static GameObject CloneVisual(GameObject source, Vector3 position, Quaternion rotation,
        Vector3 scale, bool corpseCopy = false)
    {
        if (staging == null)
        {
            staging = new GameObject("CataclismoMP inactive effect staging");
            staging.SetActive(false);
        }
        var copy = Object.Instantiate(source, position, rotation, staging.transform);
        try
        {
            if (copy.activeInHierarchy)
                throw new InvalidOperationException("Effect clone was active before component filtering.");
            if (corpseCopy)
            {
                HideCorpseHealthBars(copy);
                foreach (var blood in copy.GetComponentsInChildren<BloodPuddle>(true))
                    if (blood != null && blood.puddleRenderer != null)
                        blood.puddleRenderer.enabled = false;
            }
            var components = copy.GetComponentsInChildren<Component>(true);
            for (var i = components.Length - 1; i >= 0; i--)
                if (components[i] != null && !IsVisualComponent(components[i]))
                    Object.DestroyImmediate(components[i]);
            foreach (var component in copy.GetComponentsInChildren<Component>(true))
                if (component != null && !IsVisualComponent(component))
                    throw new InvalidOperationException("Effect clone still contains a nonvisual component.");
            copy.transform.localScale = scale;
            return copy;
        }
        catch
        {
            Object.Destroy(copy);
            throw;
        }
    }

    private static void HideCorpseHealthBars(GameObject copy)
    {
        var hidden = 0;
        foreach (var bar in copy.GetComponentsInChildren<EntityWorldUIBarVisuals>(true))
        {
            if (bar == null)
                continue;
            if (bar.gameObject != copy)
                bar.gameObject.SetActive(false);
            var mesh = bar._barMeshRenderer;
            if (mesh != null && (mesh.transform == copy.transform || mesh.transform.IsChildOf(copy.transform)))
                mesh.enabled = false;
            hidden++;
        }
        if (trace && hidden > 0)
            log.LogInfo($"Co-op guest hid {hidden} copied world UI bars on a corpse.");
    }

    private static bool IsVisualComponent(Component component) =>
        component.TryCast<Transform>() != null || component.TryCast<Renderer>() != null
        || component.TryCast<MeshFilter>() != null || component.TryCast<LODGroup>() != null
        || component.TryCast<ParticleSystem>() != null || component.TryCast<Light>() != null
        || component.TryCast<UnityEngine.VFX.VisualEffect>() != null;

    private static void Activate(Visual visual)
    {
        var root = visual.Root;
        root.SetActive(false);
        root.transform.SetParent(null, true);
        root.SetActive(true);
        var systems = root.GetComponentsInChildren<ParticleSystem>(false);
        visual.Particles = new ParticleSystem[systems.Length];
        for (var i = 0; i < systems.Length; i++)
        {
            var particles = systems[i];
            if (!particles.isPlaying)
                particles.Play(false);
            visual.Particles[i] = particles;
        }
        var graphs = root.GetComponentsInChildren<UnityEngine.VFX.VisualEffect>(false);
        visual.Graphs = new UnityEngine.VFX.VisualEffect[graphs.Length];
        for (var i = 0; i < graphs.Length; i++)
        {
            graphs[i].pause = true;
            visual.Graphs[i] = graphs[i];
        }
    }

    private static void FinishFlight(Visual visual, Vector3 position)
    {
        if (!visual.Flying)
            return;
        visual.Flying = false;
        visual.Root.transform.position = position;
        StopTravel(visual);
        PlaySound(visual.Impact, position);
        foreach (var renderer in visual.Root.GetComponentsInChildren<MeshRenderer>(false))
            renderer.enabled = false;
        foreach (var particles in visual.Root.GetComponentsInChildren<ParticleSystem>(false))
            particles.Stop(false, ParticleSystemStopBehavior.StopEmitting);
        visual.Expires = Time.realtimeSinceStartup + 0.35f;
    }

    private static void StopTravel(Visual visual)
    {
        if (!visual.Travel.isValid())
            return;
        visual.Travel.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
        visual.Travel.release();
        visual.Travel = default;
    }

    internal static void Discard(Visual visual)
    {
        if (visual == null)
            return;
        StopTravel(visual);
        if (visual.Root != null)
            Object.Destroy(visual.Root);
    }

    internal static void Present(float now, long stamp, long ticks)
    {
        displayedTicks = ticks;
        while (pendingEffects.TryPeek(out var effect, out var next) && next.Stamp <= stamp)
        {
            pendingEffects.Dequeue();
            queuedEffects.Remove(next.Id);
            if (next.Stamp >= stamp - 500 || effect[4] == "timed-stock")
                Receive(effect);
        }
        for (var i = visuals.Count - 1; i >= 0; i--)
        {
            var visual = visuals[i];
            try
            {
                var active = visual.GameTime is { } timing ? ticks < timing.End : visual.Flying || now < visual.Expires;
                if (active && visual.Root != null)
                {
                    var elapsed = now - visual.Started;
                    if (visual.Flying)
                        PresentFlight(visual, (float)((ticks - visual.FlightStart) / (double)TimeSpan.TicksPerSecond));
                    else if (visual.Beam != null)
                        visual.Beam.SetPosition(1, Vector3.Lerp(visual.Path[1], visual.Path[2], elapsed / visual.Duration));
                    else if (visual.DeathAsset != null)
                        PresentDeath(visual, elapsed);
                    if (visual.ShieldRenderer != null && visual.GameTime is { } shield)
                        PresentShieldVisual(visual, ticks, shield.Start);
                    foreach (var particles in visual.Particles ?? Array.Empty<ParticleSystem>())
                        AdvanceParticles(particles);
                    foreach (var graph in visual.Graphs ?? Array.Empty<UnityEngine.VFX.VisualEffect>())
                        if (graph != null)
                            graph.Simulate(Mathf.Min(0.05f, Time.unscaledDeltaTime), 1);
                    continue;
                }
            }
            catch (Exception error)
            {
                Warn("presentation", error.Message);
            }
            if (trace && visual.ShieldRenderer != null && visual.GameTime is { } expired)
                log.LogInfo($"Co-op guest shield visual expired at game ticks {ticks} (host end={expired.End}).");
            flights.Remove(visual.ProjectileId);
            Discard(visual);
            visuals.RemoveAt(i);
        }
        if (earlyImpacts.Count > 0)
            foreach (var id in earlyImpacts.Keys.Where(id => id <= latestCue - ReceiveWindow).ToArray())
                earlyImpacts.Remove(id);
    }

    private static void PresentFlight(Visual visual, float elapsed)
    {
        if (elapsed >= visual.Duration)
        {
            FinishFlight(visual, visual.Path[^1]);
            return;
        }
        var distance = visual.Distances[^1] * elapsed / visual.Duration;
        var i = 1;
        while (i < visual.Distances.Length - 1 && visual.Distances[i] < distance)
            i++;
        var from = visual.Path[i - 1];
        var to = visual.Path[i];
        var position = Vector3.Lerp(from, to, Mathf.InverseLerp(visual.Distances[i - 1], visual.Distances[i], distance));
        visual.Root.transform.SetPositionAndRotation(position, FacingAlong(to - from));
        if (visual.Travel.isValid())
            visual.Travel.set3DAttributes(RuntimeUtils.To3DAttributes(position));
    }

    private static void PresentDeath(Visual visual, float elapsed)
    {
        var fade = visual.CorpseFade <= 0f ? 0f : Mathf.Clamp01((elapsed - visual.CorpseHold) / visual.CorpseFade);
        var puddle = visual.Puddle;
        if (puddle != null)
            SetPuddle(puddle, elapsed, fade);
        if (visual.DeathBlocks != null)
        {
            var start = Time.timeSinceLevelLoad - Mathf.Min(elapsed, Mathf.Max(0f, visual.LastDeathFrame));
            var blood = puddle?.BloodiesBody == true ? Evaluate(puddle.BloodCurve, elapsed / puddle.BloodSeconds) : 0f;
            foreach (var (renderer, block, index) in visual.DeathBlocks)
            {
                if (visual.LastDeathFrame >= 0f)
                    block.SetFloat(BakedCastleAnimatorComponent.AnimationStartTime, start);
                if (puddle?.BloodiesBody == true)
                    block.SetFloat(BloodPuddle.BloodProgress, blood);
                if (fade > 0f)
                    block.SetFloat(UnitEntity.FadeAlphaId, 1f - fade);
                renderer.SetPropertyBlock(block, index);
            }
        }
        if (visual.Clip != null)
            visual.Clip.SampleAnimation(visual.Root, Mathf.Min(elapsed, visual.Clip.length));
        if (visual.Falling)
        {
            visual.Root.transform.position += Vector3.down * 1.7f * Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            visual.Root.transform.Rotate(24f * Mathf.Min(Time.unscaledDeltaTime, 0.05f), 0f, 0f);
        }
    }

    private static void SetPuddle(PuddleVisual puddle, float elapsed, float fade)
    {
        if (puddle.Renderer == null)
            return;
        var spread = Evaluate(puddle.GrowCurve, (elapsed - puddle.Delay) / puddle.GrowSeconds);
        var size = puddle.FullScale;
        puddle.Mesh.localScale = new Vector3(size.x * spread, size.y, size.z * spread);
        puddle.Material.SetFloat(BloodPuddle.PuddleAlpha, 1f - Evaluate(puddle.FadeCurve, fade));
        puddle.Renderer.SetPropertyBlock(puddle.Material);
    }

    private static float Evaluate(AnimationCurve curve, float progress)
    {
        progress = Mathf.Clamp01(progress);
        return curve != null && progress is > 0f and < 1f ? Mathf.Clamp01(curve.Evaluate(progress)) : progress;
    }

    internal static void PlayEntitySound(WorldEntity entity, EntityAction action, Vector3 position)
    {
        try
        {
            PlayEntitySound(entity._soundManager, entity.GetEntityType(), action, position);
        }
        catch (Exception error)
        {
            Warn("entity sound", error.Message);
        }
    }

    private static void PlayEntitySound(CastleSoundManager manager, EntityType type, EntityAction action, Vector3 position)
    {
        if (type == null || manager == null)
            return;
        try
        {
            manager.PlayOneShotEntityActionAt(type, action, position, false);
        }
        catch (Exception error)
        {
            Warn("entity sound", error.Message);
        }
    }

    private static void PlaySound(EventReference sound, Vector3 position)
    {
        if (!sound.IsNull)
            RuntimeManager.PlayOneShot(sound, position);
    }

    private static Quaternion FacingAlong(Vector3 direction) =>
        direction.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(direction) : Quaternion.identity;

    private static string Key(string name) => Uri.EscapeDataString(name);

    private static string PositionText(Vector3 p) => FormattableString.Invariant($"{p.x:F3} {p.y:F3} {p.z:F3}");

    private static void Warn(string key, string details)
    {
        if (warnings.Count < 64 && warnings.Add(key))
            log.LogWarning($"Co-op effects {key}: {details}");
    }
}
