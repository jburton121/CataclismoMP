using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishSync
{
    private enum ReconnectStage { None, Waiting, Loading, Baseline, Snapshot }

    private static ReconnectStage reconnectStage;
    private static ulong boundGuest;
    private static int hostDifficulty;
    private static float nextReconnectAnnouncement;
    private static bool guestDetached, guestRejoining, baselineAccepted;
    private static long pendingLiveStamp = -1;

    internal static bool IsInvitedGuest(ulong peer)
    {
        var allowed = pendingSavedSkirmish?.Guest ?? boundGuest;
        return allowed == 0 || peer == allowed;
    }
    internal static bool CanInviteReconnect => !guest && level != null && SkirmishOrders.HasHostSession
        && !SkirmishOrders.HostMatchEnded;
    internal static bool HostCanPublish => !guest && level != null && localTerrain != null && localTerrain == remoteTerrain
        && (reconnectStage is ReconnectStage.None or ReconnectStage.Snapshot) && connection.HasCompatiblePeer;

    internal static bool GuestRejoining => guestRejoining;
    internal static bool HostResynchronizing => !guest && reconnectStage != ReconnectStage.None;

    private static void SuspendHostPeer()
    {
        remoteTerrain = null;
        reconnectStage = ReconnectStage.Waiting;
        SkirmishOrders.SuspendGuestOrders();
    }

    internal static void RequestReconnect()
    {
        if (guest || level == null || !connection.IsHost || !SkirmishOrders.HasHostSession
            || boundGuest == 0 || connection.PeerId != boundGuest
            || reconnectStage is not (ReconnectStage.Waiting or ReconnectStage.None))
            return;
        if (SkirmishOrders.HostMatchEnded)
        {
            connection.Send("rejoin-ended");
            return;
        }

        SuspendHostPeer();
        match = Guid.NewGuid().ToString("N");
        hostPaused = null;
        reconnectStage = ReconnectStage.Loading;
        nextReconnectAnnouncement = 0;
        SkirmishOrders.AttachReturningGuest(match);
        SkirmishWaveHud.Clear();
        SkirmishObjective.Clear();
        SkirmishFog.Clear();
        connection.SetStatus("Returning guest is loading the live Skirmish.");
    }

    private static bool ReceiveReconnect(string[] parts)
    {
        if (guestDetached)
            return true;
        switch (parts[1])
        {
            case "depart" when !guest && parts.Length == 3:
                SuspendHostPeer();
                connection.SetStatus("Guest returned to the menu. The host match is still running.");
                return true;
            case "stock-anchor" when guestRejoining && !baselineAccepted:
                SkirmishWorld.ReceiveStockAnchor(parts);
                return true;
            case "stock-baseline" when guestRejoining && parts.Length == 3:
                baselineAccepted = true;
                SkirmishWorld.ReconcileStockBaseline();
                return true;
            case "stock-baseline-ok" when !guest && reconnectStage == ReconnectStage.Baseline && parts.Length == 3:
                if (SkirmishWorld.StockAnchorsSent)
                    reconnectStage = ReconnectStage.Snapshot;
                return true;
            case "live" when guestRejoining && parts.Length == 4:
                if (SkirmishOrders.Counter(parts[3], out var stamp))
                    pendingLiveStamp = stamp;
                return true;
            case "rejoined" when !guest && reconnectStage == ReconnectStage.None && parts.Length == 3:
                SkirmishOrders.FinishReturningGuest();
                connection.SetStatus("Guest rejoined the live Skirmish.");
                return true;
        }
        if (guest && parts[1] == "outcome")
            pendingLiveStamp = -1;
        return false;
    }

    private static void TickReconnect()
    {
        if (!connection.HasCompatiblePeer || guestDetached)
            return;
        if (guestRejoining)
        {
            if (remoteTerrain == null && localTerrain != null && Time.realtimeSinceStartup >= nextReconnectAnnouncement)
            {
                nextReconnectAnnouncement = Time.realtimeSinceStartup + 2f;
                connection.Send($"match ready {match} {localTerrain}");
            }
            if (baselineAccepted && SkirmishWorld.StockBaselineReady && connection.Send($"match stock-baseline-ok {match}"))
                baselineAccepted = false;
            if (pendingLiveStamp >= 0 && SkirmishOrders.GuestProgressionReady && SkirmishWorld.PresentedSnapshot(pendingLiveStamp)
                && SkirmishFog.HasReceivedSnapshot && connection.Send($"match rejoined {match}"))
            {
                pendingLiveStamp = -1;
                SkirmishOrders.EnableGuestOrders("Rejoined the live Skirmish.");
            }
            return;
        }

        switch (reconnectStage)
        {
            case ReconnectStage.Loading:
                if (Time.realtimeSinceStartup < nextReconnectAnnouncement)
                    break;
                nextReconnectAnnouncement = Time.realtimeSinceStartup + 2f;
                connection.Send(FormattableString.Invariant($"match rejoin {match} {MapKey} {hostDifficulty}"));
                CheckTerrain();
                break;
            case ReconnectStage.Baseline:
                SkirmishWorld.PublishStockAnchors();
                break;
            case ReconnectStage.Snapshot:
                var previousFailures = connection.ReliableSendFailures;
                SkirmishWaveHud.Publish(connection, match, level._timeManager);
                SkirmishObjective.Publish(connection, match, force: true);
                PublishHostClock(level._timeManager);
                if (SkirmishOrders.PublishReconnectSnapshot() && connection.ReliableSendFailures == previousFailures
                    && connection.Send(FormattableString.Invariant($"match live {match} {SkirmishWorld.LastSnapshotStamp}")))
                    reconnectStage = ReconnectStage.None;
                break;
        }
    }

    private static void PublishHostClock(TimeManager clock)
    {
        var paused = clock.GetCurrentTimeState() == TimeState.Pause;
        if (paused != hostPaused && connection.Send($"match clock {match} {(paused ? "paused" : "running")}"))
            hostPaused = paused;
    }

    private static void ClearReconnect()
    {
        reconnectStage = ReconnectStage.None;
        boundGuest = 0;
        hostDifficulty = 0;
        nextReconnectAnnouncement = 0;
        guestDetached = guestRejoining = baselineAccepted = false;
        pendingLiveStamp = -1;
    }
}
