using DigitalSun.Castle;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishSync
{
    private enum ReconnectStage { None, Waiting, Loading, Baseline, Snapshot, Verify, Ready }

    private static ReconnectStage reconnectStage;
    private static ulong boundGuest;
    private static int hostDifficulty;
    private static float nextReconnectAnnouncement;
    private static bool guestDetached, guestRejoining, baselineAccepted;

    internal static bool IsInvitedGuest(ulong peer)
    {
        var allowed = pendingSavedSkirmish?.Guest ?? boundGuest;
        return allowed == 0 || peer == allowed;
    }
    internal static bool CanInviteReconnect => !guest && level != null && SkirmishOrders.HasHostSession
        && !SkirmishOrders.HostMatchEnded;
    internal static bool HostCanPublish => !guest && level != null && localTerrain != null && localTerrain == remoteTerrain
        && (reconnectStage is ReconnectStage.None or ReconnectStage.Snapshot or ReconnectStage.Verify or ReconnectStage.Ready)
        && connection.HasCompatiblePeer;

    internal static bool GuestRejoining => guestRejoining;
    internal static bool HostResynchronizing => !guest && reconnectStage != ReconnectStage.None;

    private static void SuspendHostPeer()
    {
        ClearSnapshotTransfer();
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
        StartReconnectDeadline(loading: true);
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
                StartReconnectDeadline();
                return true;
            case "stock-baseline" when guestRejoining && parts.Length == 3:
                baselineAccepted = true;
                SkirmishWorld.ReconcileStockBaseline();
                StartReconnectDeadline();
                return true;
            case "stock-baseline-ok" when !guest && reconnectStage == ReconnectStage.Baseline && parts.Length == 3:
                if (SkirmishWorld.StockAnchorsSent)
                {
                    reconnectStage = ReconnectStage.Snapshot;
                    StartReconnectDeadline();
                }
                return true;
        }
        if (guest && parts[1] == "outcome")
        {
            ClearSnapshotTransfer();
            guestRejoining = false;
        }
        return false;
    }

    private static void TickReconnect()
    {
        if (!connection.HasCompatiblePeer || guestDetached)
            return;
        if (!guest && SkirmishOrders.HostMatchEnded && reconnectStage is not (ReconnectStage.None or ReconnectStage.Waiting))
        {
            connection.Send("rejoin-ended");
            SuspendHostPeer();
            return;
        }
        if (reconnectDeadline > 0 && Time.realtimeSinceStartup > reconnectDeadline)
        {
            if (!guest || guestRejoining)
                AbortSnapshot("the connection made no sync progress");
            return;
        }
        if (guestRejoining)
        {
            if (remoteTerrain == null && localTerrain != null && Time.realtimeSinceStartup >= nextReconnectAnnouncement)
            {
                nextReconnectAnnouncement = Time.realtimeSinceStartup + 2f;
                connection.Send($"match ready {match} {localTerrain}");
            }
            if (baselineAccepted && SkirmishWorld.StockBaselineReady && connection.Send($"match stock-baseline-ok {match}"))
            {
                baselineAccepted = false;
                StartReconnectDeadline();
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
                if (SkirmishWorld.PublishStockAnchors())
                    StartReconnectDeadline();
                break;
            case ReconnectStage.Snapshot:
                PublishSnapshotTransfer();
                break;
            case ReconnectStage.Ready:
                FinishSnapshotTransfer();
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
        reconnectDeadline = 0;
    }
}
