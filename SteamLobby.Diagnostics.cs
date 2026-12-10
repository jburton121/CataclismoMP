using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.Attributes;
using Steamworks;
using UnityEngine;

namespace CataclismoMP;

public sealed partial class SteamLobby
{
    private const int DiagnosticsChannel = 220;
    private GuestDiagnostics guestDiagnostics;
    private string finishedDiagnosticMatch;
    private string expectedDiagnosticMatch;
    private float diagnosticDeadline;
    private bool diagnosticReceived;
    private GUIContent shareDiagnosticsButton;
    private GUIContent stopDiagnosticsButton;

    internal bool CanOfferGuestDiagnostics => !isHost && HasCompatiblePeer
        && SkirmishSync.GuestDiagnosticsMatch is { } match && match != finishedDiagnosticMatch;

    private void DrawGuestDiagnostics()
    {
        if (!CanOfferGuestDiagnostics)
            return;
        var button = guestDiagnostics == null
            ? shareDiagnosticsButton ??= new GUIContent("Share guest logs after match or crash",
                "Send recent co-op logs to this host at match end or after reconnecting from a crash.")
            : stopDiagnosticsButton ??= new GUIContent("Stop sharing guest logs", "Discard the buffered report and crash checkpoint.");
        if (!GUILayout.Button(button))
            return;
        if (guestDiagnostics == null)
        {
            guestDiagnostics = new GuestDiagnostics(SkirmishSync.GuestDiagnosticsMatch, log);
            var path = CrashCheckpointPath();
            crashCheckpoint = new GuestCrashCheckpoint(guestDiagnostics, log, path);
        }
        else
            CancelGuestDiagnostics();
    }

    internal void CancelGuestDiagnostics()
    {
        crashCheckpoint?.Dispose();
        crashCheckpoint = null;
        guestDiagnostics?.Dispose();
        guestDiagnostics = null;
    }

    [HideFromIl2Cpp]
    internal void FinishGuestDiagnostics(string match)
    {
        if (isHost || finishedDiagnosticMatch == match)
            return;
        finishedDiagnosticMatch = match;
        var capture = guestDiagnostics;
        guestDiagnostics = null;
        crashCheckpoint?.Dispose();
        crashCheckpoint = null;
        if (capture == null)
            return;
        try
        {
            using (capture)
            {
                if (!HasCompatiblePeer || capture.Match != match)
                    return;
                var report = capture.Finish();
                if (report.Length <= GuestDiagnostics.MaxPacketBytes && SendPacket(report, report.Length, DiagnosticsChannel, null))
                    log.LogInfo("Co-op guest post-match diagnostics queued for the host.");
                else
                    log.LogWarning("Co-op guest post-match diagnostics could not be sent.");
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest post-match diagnostics failed: {error.Message}");
        }
    }

    [HideFromIl2Cpp]
    internal void ExpectGuestDiagnostics(string match)
    {
        if (!isHost || !HasCompatiblePeer || expectedDiagnosticMatch == match)
            return;
        expectedDiagnosticMatch = match;
        diagnosticReceived = false;
        diagnosticDeadline = Time.realtimeSinceStartup + 30f;
    }

    private void ReceiveGuestDiagnostics()
    {
        if (!isHost || !HasCompatiblePeer || expectedDiagnosticMatch == null || diagnosticReceived
            || Time.realtimeSinceStartup >= diagnosticDeadline)
            return;
        DrainDiagnosticsChannel(DiagnosticsChannel);
    }

    private void DrainDiagnosticsChannel(int channel)
    {
        try
        {
            var count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, incoming, 4);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(incoming[i]);
                    if (message.m_identityPeer.GetSteamID() != peer
                        || (message.m_nFlags & Constants.k_nSteamNetworkingSend_Reliable) == 0
                        || message.m_cbSize is <= 0 or > GuestDiagnostics.MaxPacketBytes)
                        continue;
                    var bytes = new byte[message.m_cbSize];
                    Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                    if (channel == CrashDiagnosticsChannel)
                    {
                        AcceptCrashDiagnostics(bytes);
                        continue;
                    }
                    if (diagnosticReceived)
                        continue;
                    var report = GuestDiagnostics.Decode(expectedDiagnosticMatch, bytes);
                    if (report == null)
                        continue;
                    diagnosticReceived = true;
                    log.LogInfo($"Co-op guest post-match diagnostics\n{report}");
                }
            }
            finally
            {
                for (var i = 0; i < count; i++)
                    SteamNetworkingMessage_t.Release(incoming[i]);
            }
        }
        catch (Exception error)
        {
            if (channel == CrashDiagnosticsChannel)
                crashDeadline = 0f;
            else
                diagnosticDeadline = 0f;
            log.LogWarning($"Co-op guest post-match diagnostics could not be read: {error.Message}");
        }
    }
}
