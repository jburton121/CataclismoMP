using System.Collections;
using BepInEx.Logging;
using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static class HorrorVisuals
{
    private const int MaxFrameSamples = 8;
    private const int ContactIntervalMs = 1000 / MaxFrameSamples;
    private static readonly Dictionary<int, Actor> actors = new();
    private static readonly List<(Actor Actor, long Stamp, int Target)> frameSamples = new(MaxFrameSamples);
    private static ManualLogSource log;
    private static bool trace;
    private static long nextContactTrace;

    internal static bool CorrectGuest { get; private set; } = true;

    private sealed class Actor(int id, WorldEntity entity, CastleAgent agent, bool guest)
    {
        internal readonly int Id = id;
        internal readonly WorldEntity Entity = entity;
        internal readonly CastleAgent Agent = agent;
        internal readonly bool Guest = guest;
        internal Transform Root;
        internal Transform Visual;
        internal Renderer Body;
        internal bool Corrected;
        internal bool Warned;
        internal long NextBind;
        internal string Role => Guest ? "guest" : "host";
    }

    private readonly record struct Sample(Vector3 Root, Vector3 Visual, Vector3 Body, Vector3 Bounds, bool Visible);

    internal static void Install(ManualLogSource logger, bool tracing)
    {
        log = logger;
        trace = tracing;
        log.LogInfo($"Co-op horror visual correction available (protocol {Plugin.NetworkProtocol}).");
    }

    internal static void Track(int id, WorldEntity entity, CastleAgent agent, bool guest)
    {
        if (agent == null || (!guest && !trace) || actors.ContainsKey(id))
            return;
        actors.Add(id, new Actor(id, entity, agent, guest));
    }

    internal static void Untrack(int id)
    {
        if (actors.Remove(id, out var actor))
            RestoreStock(actor);
    }

    internal static void Clear()
    {
        foreach (var actor in actors.Values)
            RestoreStock(actor);
        actors.Clear();
        frameSamples.Clear();
        nextContactTrace = 0L;
    }

    internal static void ToggleCorrection()
    {
        CorrectGuest = !CorrectGuest;
        log.LogInfo($"Co-op guest horror visuals mode={(CorrectGuest ? "corrected" : "stock baseline")}.");
    }

    internal static void Present(int id)
    {
        if (!actors.TryGetValue(id, out var actor) || !actor.Guest)
            return;
        if (!CorrectGuest)
        {
            RestoreStock(actor);
            return;
        }
        if (actor.Corrected || !Bind(actor) || !actor.Agent.enableUpdateSmoothing)
            return;

        // The stock reset only runs while smoothing is enabled and resets the visual in local space.
        if (actor.Visual != actor.Root)
            actor.Agent.ResetVisualPosition();
        actor.Agent.enableUpdateSmoothing = false;
        actor.Corrected = true;
    }

    private static void RestoreStock(Actor actor)
    {
        if (!actor.Corrected)
            return;
        if (actor.Agent != null)
            actor.Agent.enableUpdateSmoothing = true;
        actor.Corrected = false;
    }

    private static bool Bind(Actor actor)
    {
        if (actor.Entity == null || actor.Agent == null)
            return false;
        if (actor.Root != null && actor.Visual != null && actor.Body != null)
            return true;
        var now = SkirmishWorld.Timestamp;
        if (now < actor.NextBind)
            return false;
        actor.NextBind = now + 250;
        var root = actor.Entity.transform;
        var visual = actor.Agent.visualTransform;
        if (root == null || visual == null || actor.Entity.visualsContainer == null)
            return false;
        if (visual != root && !visual.IsChildOf(root))
        {
            WarnBinding(actor, "the agent visual is outside the entity root");
            return false;
        }
        var renderers = actor.Entity.visualsContainer.GetMainVisualRenderers();
        if (renderers == null || renderers.Count == 0)
            return false;
        Renderer body = null;
        foreach (var renderer in renderers)
        {
            if (renderer == null || renderer.transform is not { } node || node == null
                || (node != visual && !node.IsChildOf(visual)))
                continue;
            body = renderer;
            if (renderer.enabled && renderer.gameObject.activeInHierarchy)
                break;
        }
        if (body == null)
        {
            WarnBinding(actor, "the agent visual does not contain a main body renderer");
            return false;
        }
        actor.Root = root;
        actor.Visual = visual;
        actor.Body = body;
        return true;
    }

    private static void WarnBinding(Actor actor, string cause)
    {
        if (actor.Warned)
            return;
        actor.Warned = true;
        log.LogWarning($"Co-op {actor.Role} horror visual binding id={actor.Id} skipped because {cause}.");
    }

    internal static bool TraceContact(int id, int target, long stamp)
    {
        if (!trace || frameSamples.Count >= MaxFrameSamples)
            return false;
        var now = SkirmishWorld.Timestamp;
        if (now < nextContactTrace || !actors.TryGetValue(id, out var actor))
            return false;
        nextContactTrace = now + ContactIntervalMs;
        frameSamples.Add((actor, stamp, target));
        return true;
    }

    internal static IEnumerator ObserveFrames()
    {
        var endOfFrame = new WaitForEndOfFrame();
        while (true)
        {
            yield return endOfFrame;
            foreach (var (actor, stamp, target) in frameSamples)
            {
                if (!actors.TryGetValue(actor.Id, out var current) || current != actor || !Bind(actor))
                    continue;
                var sample = Read(actor);
                var gap = (sample.Visual - sample.Root).magnitude;
                log.LogInfo(FormattableString.Invariant($"Co-op {actor.Role} horror frame id={actor.Id} stamp={stamp} target={target} smoothing={actor.Agent.enableUpdateSmoothing} root={sample.Root} visual={sample.Visual} body={sample.Body} bounds={sample.Bounds} visible={sample.Visible} visualGap={gap:F3}."));
            }
            frameSamples.Clear();
        }
    }

    private static Sample Read(Actor actor) => new(actor.Root.position, actor.Visual.position, actor.Body.transform.position,
        actor.Body.bounds.center, actor.Body.enabled && actor.Body.gameObject.activeInHierarchy && actor.Body.isVisible);
}
