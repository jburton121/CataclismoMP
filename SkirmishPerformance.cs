using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private static SkirmishPerformance performance;

    internal static void ConfigurePerformance(bool enabled) => performance = enabled ? new() : null;

    internal static void SamplePerformance()
    {
        if (performance == null || match == null || !connection.HasCompatiblePeer
            || performance.Sample(Time.realtimeSinceStartupAsDouble) is not { } window)
            return;
        var role = guest ? "guest" : "host";
        var horrors = guest
            ? replicas.Values.Count(replica => replica.Unit && IsLivingHorror(replica.Entity))
            : tracked.Values.Count(item => item.Unit && IsLivingHorror(item.Entity));
        log.LogInfo(FormattableString.Invariant(
            $"Co-op perf {role} wallSec={window.WallSeconds:F2} frames={window.Frames} p50Ms={window.P50:F1} p95Ms={window.P95:F1} p99Ms={window.P99:F1} horrors={horrors} hostGameSec={window.HostGameSeconds:F2} {(guest ? "snapshotsReceived" : "snapshotsSent")}={window.Snapshots} sequence={sequence}."));
    }
}

internal sealed class SkirmishPerformance
{
    private readonly List<float> frameTimes = new(1024);
    private double windowStart = -1;
    private double lastFrame;
    private long latestHostTicks = -1;
    private long windowHostTicks;
    private int snapshots;

    internal readonly record struct Window(double WallSeconds, int Frames, float P50, float P95, float P99,
        double HostGameSeconds, int Snapshots);

    internal void ObserveSnapshot(long hostTicks, bool delivered)
    {
        latestHostTicks = hostTicks;
        if (delivered)
            ++snapshots;
    }

    internal Window? Sample(double now)
    {
        if (latestHostTicks < 0)
            return null;
        if (windowStart < 0)
        {
            lastFrame = now;
            StartWindow(now);
            return null;
        }
        frameTimes.Add((float)((now - lastFrame) * 1000));
        lastFrame = now;
        if (now - windowStart < 5)
            return null;
        frameTimes.Sort();
        var window = new Window(now - windowStart, frameTimes.Count,
            Percentile(0.50), Percentile(0.95), Percentile(0.99),
            TimeSpan.FromTicks(latestHostTicks - windowHostTicks).TotalSeconds, snapshots);
        StartWindow(now);
        return window;
    }

    internal void Clear()
    {
        latestHostTicks = -1;
        StartWindow(-1);
    }

    private void StartWindow(double now)
    {
        windowStart = now;
        windowHostTicks = latestHostTicks;
        snapshots = 0;
        frameTimes.Clear();
    }

    private float Percentile(double fraction) => frameTimes[(int)Math.Ceiling(frameTimes.Count * fraction) - 1];
}
