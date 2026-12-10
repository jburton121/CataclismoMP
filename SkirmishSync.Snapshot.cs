using System.Diagnostics;
using UnityEngine;

namespace CataclismoMP;

internal static partial class SkirmishSync
{
    internal const int SnapshotRowLimit = 131072;
    private const int SnapshotSendBudget = 64;
    private static readonly List<string> outgoingSnapshot = new();
    private static readonly Queue<string[]> incomingSnapshot = new();
    private static readonly HashSet<int> snapshotRoster = new();
    private static int outgoingIndex, incomingCount, incomingExpected, snapshotPass, snapshotFog, snapshotObjectives;
    private static long snapshotStamp;
    private static bool snapshotEnded, snapshotAcked, snapshotFailed, applyingSnapshot;
    private static float reconnectDeadline, nextSnapshotVerify;
    internal static bool WaitingForSnapshotRows => guestRejoining && !snapshotFailed && snapshotPass != 0
        && (!snapshotEnded || incomingSnapshot.Count != 0);

    internal static void StartReconnectDeadline(bool loading = false) =>
        reconnectDeadline = Time.realtimeSinceStartup + (loading ? 60f : 20f);

    private static void ClearSnapshotTransfer()
    {
        outgoingSnapshot.Clear();
        incomingSnapshot.Clear();
        snapshotRoster.Clear();
        outgoingIndex = incomingCount = incomingExpected = snapshotPass = snapshotFog = snapshotObjectives = 0;
        snapshotStamp = 0;
        snapshotEnded = snapshotAcked = snapshotFailed = applyingSnapshot = false;
        reconnectDeadline = nextSnapshotVerify = 0;
    }

    private static void AbortSnapshot(string reason)
    {
        if (guest)
        {
            snapshotFailed = true;
            guestRejoining = false;
            incomingSnapshot.Clear();
            SkirmishOrders.SuspendGuestOrders();
        }
        else
        {
            connection.Send($"match snapshot-abort {match}");
            ClearSnapshotTransfer();
            SuspendHostPeer();
        }
        connection.SetStatus($"Skirmish sync stopped: {reason}. Use Resync Match or rejoin from the menu.");
    }

    internal static void FailSnapshotRow(string reason)
    {
        if (applyingSnapshot && !snapshotFailed)
            AbortSnapshot(reason);
    }

    private static bool CaptureSnapshot()
    {
        outgoingSnapshot.Clear();
        outgoingIndex = -1;
        if (!connection.CaptureSnapshot(outgoingSnapshot, () =>
        {
            SkirmishWaveHud.Publish(connection, match, level._timeManager);
            SkirmishObjective.Publish(connection, match, force: true);
            hostPaused = null;
            PublishHostClock(level._timeManager);
            return SkirmishOrders.PublishReconnectSnapshot();
        }))
            return false;
        snapshotStamp = SkirmishWorld.LastSnapshotStamp;
        snapshotFog = Math.Max(1, SkirmishFog.SentRevision);
        snapshotObjectives = SkirmishObjective.SentRevision;
        log.LogInfo($"Co-op host captured snapshot {snapshotPass} stamp={snapshotStamp} rows={outgoingSnapshot.Count}.");
        return true;
    }

    private static void PublishSnapshotTransfer()
    {
        if (snapshotPass == 0)
        {
            snapshotPass = 1;
            if (!CaptureSnapshot())
            {
                AbortSnapshot("the host could not capture a complete snapshot");
                return;
            }
        }
        if (outgoingIndex == -1)
        {
            if (!connection.Send(FormattableString.Invariant($"match snapshot-begin {match} {snapshotPass} {snapshotStamp} {snapshotFog} {snapshotObjectives} {outgoingSnapshot.Count}")))
                return;
            outgoingIndex = 0;
            StartReconnectDeadline();
        }

        var remaining = SnapshotSendBudget;
        while (outgoingIndex < outgoingSnapshot.Count && remaining-- > 0)
        {
            var original = outgoingSnapshot[outgoingIndex];
            var first = original.IndexOf(' ', 6);
            var endOfId = first + 1 + match.Length;
            var packet = FormattableString.Invariant(
                $"match snapshot-row {match} {snapshotPass} {outgoingIndex} {original[6..first]}{original[endOfId..]}");
            if (!connection.Send(packet))
                return;
            outgoingIndex++;
            StartReconnectDeadline();
        }
        if (outgoingIndex == outgoingSnapshot.Count && connection.Send($"match snapshot-end {match} {snapshotPass}"))
        {
            outgoingSnapshot.Clear();
            reconnectStage = ReconnectStage.Verify;
            StartReconnectDeadline();
        }
    }

    private static bool ReceiveSnapshotControl(string[] p)
    {
        switch (p[1])
        {
            case "snapshot-begin" when guest && guestRejoining:
                if (p.Length != 8 || !SkirmishOrders.Integer(p[3], out var pass) || pass != snapshotPass + 1 || pass > 2
                    || !SkirmishOrders.Counter(p[4], out snapshotStamp) || !SkirmishOrders.Integer(p[5], out snapshotFog)
                    || snapshotFog <= 0 || !SkirmishOrders.Integer(p[6], out snapshotObjectives) || snapshotObjectives < 0
                    || !SkirmishOrders.Integer(p[7], out incomingExpected)
                    || incomingExpected is < 1 or > SnapshotRowLimit || (pass == 2 && !snapshotAcked))
                    AbortSnapshot("invalid snapshot header");
                else
                {
                    snapshotPass = pass;
                    incomingCount = 0;
                    snapshotEnded = snapshotAcked = false;
                    snapshotRoster.Clear();
                    StartReconnectDeadline();
                    connection.SetStatus(pass == 1 ? "Restoring the host’s Skirmish…" : "Applying changes made during resync…");
                }
                return true;
            case "snapshot-row" when guest && guestRejoining:
                if (p.Length < 6 || snapshotPass == 0 || snapshotEnded
                    || !SkirmishOrders.Integer(p[3], out var rowPass) || rowPass != snapshotPass
                    || !SkirmishOrders.Integer(p[4], out var index) || index != incomingCount || incomingCount >= incomingExpected
                    || !IsSnapshotRecord(p[5]))
                    AbortSnapshot("missing or invalid snapshot row");
                else
                {
                    var row = new string[p.Length - 3];
                    row[0] = "match";
                    row[1] = p[5];
                    row[2] = match;
                    Array.Copy(p, 6, row, 3, p.Length - 6);
                    incomingSnapshot.Enqueue(row);
                    incomingCount++;
                    StartReconnectDeadline();
                }
                return true;
            case "snapshot-end" when guest && guestRejoining:
                if (p.Length != 4 || !SkirmishOrders.Integer(p[3], out var endPass) || endPass != snapshotPass
                    || snapshotPass == 0 || snapshotEnded || incomingCount != incomingExpected)
                    AbortSnapshot("incomplete snapshot");
                else
                    snapshotEnded = true;
                return true;
            case "snapshot-roster" when guest && applyingSnapshot:
                foreach (var value in p.AsSpan(3))
                {
                    if (!SkirmishOrders.Integer(value, out var id) || id < 0 || !snapshotRoster.Add(id))
                    {
                        AbortSnapshot("duplicate or invalid snapshot entity ID");
                        break;
                    }
                }
                return true;
            case "snapshot-ok" when !guest && reconnectStage == ReconnectStage.Verify:
                if (p.Length != 5 || !SkirmishOrders.Integer(p[3], out var acknowledged) || acknowledged != snapshotPass
                    || !SkirmishOrders.Counter(p[4], out var stamp) || stamp != snapshotStamp || SkirmishOrders.HostMatchEnded)
                    return true;
                if (snapshotPass == 1)
                {
                    snapshotPass = 2;
                    if (!CaptureSnapshot())
                        AbortSnapshot("the host could not capture changes made during resync");
                    else
                        reconnectStage = ReconnectStage.Snapshot;
                }
                else
                {
                    reconnectStage = ReconnectStage.Ready;
                    StartReconnectDeadline();
                }
                return true;
            case "snapshot-live" when guest && guestRejoining && snapshotPass == 2 && snapshotAcked && p.Length == 3:
                guestRejoining = false;
                ClearSnapshotTransfer();
                SkirmishOrders.EnableGuestOrders("Shared Skirmish ready. Resync complete.");
                return true;
            case "snapshot-abort" when guest && p.Length == 3:
                AbortSnapshot("the host stopped the transfer");
                return true;
            case "snapshot-begin" or "snapshot-row" or "snapshot-roster" or "snapshot-end"
                or "snapshot-ok" or "snapshot-live" or "snapshot-abort":
                return true;
            default:
                return false;
        }
    }

    private static bool IsSnapshotRecord(string verb) => verb is "wave-hud" or "objectives" or "clock" or "tech-done"
        or "researching" or "prosperity" or "cheat-unlock" or "remove" or "existing" or "spawn" or "ability-state"
        or "improved" or "construction" or "worker-assignment" or "production" or "rally-state" or "wall" or "health"
        or "guide" or "deployment" or "units" or "snapshot-roster" or "enemy-fog" or "rebuild-add" or "rebuild-remove"
        or "rebuild-ready" or "stock" or "capacity";

    private static void FinishSnapshotTransfer()
    {
        if (SkirmishOrders.HostMatchEnded || !connection.Send($"match snapshot-live {match}"))
            return;
        reconnectStage = ReconnectStage.None;
        SkirmishOrders.FinishReturningGuest();
        connection.ListLiveSkirmish(true);
        connection.SetStatus("Guest synchronized with the live Skirmish.");
        ClearSnapshotTransfer();
    }

    internal static void ApplySnapshotTransfer()
    {
        if (!guestRejoining || snapshotFailed || snapshotPass == 0)
            return;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
        for (var count = 0; count < SnapshotSendBudget && Stopwatch.GetTimestamp() < deadline
            && incomingSnapshot.TryPeek(out var row); count++)
        {
            if (!SkirmishOrders.GuestProgressionReady
                && row[1] is not ("tech-done" or "researching" or "prosperity" or "cheat-unlock"))
                break;
            incomingSnapshot.Dequeue();
            try
            {
                applyingSnapshot = true;
                Receive(row);
                if (snapshotFailed)
                    return;
                StartReconnectDeadline();
            }
            catch (Exception error)
            {
                AbortSnapshot($"could not apply {row[1]}: {error.Message}");
                return;
            }
            finally
            {
                applyingSnapshot = false;
            }
        }
        if (snapshotEnded && incomingSnapshot.Count == 0 && !snapshotAcked && Time.realtimeSinceStartup >= nextSnapshotVerify)
        {
            nextSnapshotVerify = Time.realtimeSinceStartup + 0.125f;
            if (SkirmishOrders.GuestProgressionReady
                && SkirmishFog.ReceivedRevision >= snapshotFog && SkirmishObjective.AppliedRevision >= snapshotObjectives
                && SkirmishWorld.SnapshotApplied(snapshotStamp, snapshotRoster)
                && connection.Send(FormattableString.Invariant($"match snapshot-ok {match} {snapshotPass} {snapshotStamp}")))
            {
                snapshotAcked = true;
                StartReconnectDeadline();
                log.LogInfo($"Co-op guest applied snapshot {snapshotPass} stamp={snapshotStamp} entities={snapshotRoster.Count}.");
                SkirmishWorld.TraceSnapshotPoses(snapshotStamp);
            }
        }
    }
}
