namespace CataclismoMP;

internal sealed class PresentationClock
{
    private const int Delay = 250;
    private const int PredictionLimit = 125;
    private readonly List<(long Host, long Ticks, float Scale, long Offset)> samples = new(16);
    private double cursor;
    private double gameTicks;
    private long lastLocal;

    internal bool Ready => samples.Count != 0;
    internal long CurrentTicks => (long)gameTicks;

    internal void Observe(long host, long ticks, float scale, long local)
    {
        if (Ready && (host <= samples[^1].Host || ticks < samples[^1].Ticks))
            return;
        if (samples.Count == 16)
            samples.RemoveAt(0);
        samples.Add((host, ticks, scale, local - host));
        if (samples.Count == 1)
        {
            cursor = host;
            gameTicks = ticks;
            lastLocal = local;
        }
    }

    internal (long Host, long Ticks) Advance(long local)
    {
        if (!Ready)
            return (0, 0);
        var offset = samples[0].Offset;
        for (var i = 1; i < samples.Count; i++)
            offset = Math.Min(offset, samples[i].Offset);
        var newest = samples[^1];
        var target = Math.Min(local - offset - Delay, newest.Host + PredictionLimit);
        cursor = Math.Max(cursor, Math.Min(target, cursor + Math.Max(0, local - lastLocal) * 1.10));
        lastLocal = local;
        var ticks = newest.Ticks + Math.Max(0, cursor - newest.Host) * newest.Scale * TimeSpan.TicksPerMillisecond;
        for (var i = 1; i < samples.Count; i++)
        {
            var to = samples[i];
            if (cursor > to.Host)
                continue;
            var from = samples[i - 1];
            var fraction = Math.Clamp((cursor - from.Host) / (to.Host - from.Host), 0, 1);
            ticks = from.Ticks + (to.Ticks - from.Ticks) * fraction;
            break;
        }
        gameTicks = Math.Max(gameTicks, ticks);
        return ((long)cursor, (long)gameTicks);
    }

    internal void Clear()
    {
        samples.Clear();
        cursor = gameTicks = 0;
        lastLocal = 0;
    }
}

internal readonly record struct AnimationSample(long Stamp, long Ticks, int Instance, int Kind, int Clip,
    float Phase, float Rate, bool Loop, bool Transition);

internal sealed class AnimationPlayback
{
    private readonly PriorityQueue<AnimationSample, (long Stamp, int Instance, int Order)> pending = new();
    private AnimationSample current;
    private AnimationSample reference;
    private long lastTick;
    private double phase;
    private bool stopped;

    internal AnimationSample Reference => reference;
    internal double PhaseError { get; private set; }

    internal void Queue(AnimationSample sample)
    {
        if (sample.Instance < current.Instance || sample.Instance == 0)
            return;
        if (pending.Count >= 64)
            pending.Clear();
        var order = sample.Transition ? (sample.Kind == 0 ? 1 : 0) : 2;
        pending.Enqueue(sample, (sample.Stamp, sample.Instance, order));
    }

    internal (AnimationSample Sample, float Phase, bool Stopped) Advance(long stamp, long ticks)
    {
        PhaseError = 0;
        while (pending.TryPeek(out var next, out _) && next.Stamp <= stamp)
        {
            pending.Dequeue();
            if (next.Instance < current.Instance || (next.Instance == current.Instance && next.Stamp < reference.Stamp))
                continue;
            if (next.Kind == 0)
            {
                if (next.Instance == current.Instance && !stopped)
                    phase = Math.Max(phase, Predict(reference, next.Ticks));
                if (next.Instance > current.Instance)
                    current = next;
                stopped = true;
                reference = next;
                continue;
            }
            if (next.Instance > current.Instance)
            {
                current = reference = next;
                lastTick = next.Ticks;
                phase = next.Phase;
                stopped = false;
            }
            else if (!stopped && next.Kind == current.Kind && next.Clip == current.Clip)
                reference = next;
        }
        if (!stopped && current.Kind != 0 && ticks > lastTick)
        {
            var step = (ticks - lastTick) * (double)reference.Rate / TimeSpan.TicksPerSecond;
            var error = Predict(reference, ticks) - (phase + step);
            PhaseError = error;
            phase += step + Math.Clamp(error, -step * 0.10, step * 0.10);
            lastTick = ticks;
        }
        return (current, (float)phase, stopped);
    }

    private static double Predict(AnimationSample sample, long ticks) =>
        sample.Phase + Math.Max(0, ticks - sample.Ticks) * (double)sample.Rate / TimeSpan.TicksPerSecond;
}
