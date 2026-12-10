using System.Text;
using Steamworks;
using UnityEngine;

namespace CataclismoMP;

public sealed partial class SteamLobby
{
    private const int CrashDiagnosticsChannel = 221;
    private GuestCrashCheckpoint crashCheckpoint;
    private Task<GuestCrashCheckpoint.Report> crashRead;
    private GuestCrashCheckpoint.Report awaitingCrashAck;
    private float crashDeadline;
    private (ulong Peer, string Match) lastCrashReceived;
    private string crashMatchInWindow;

    private string CrashCheckpointPath() =>
        GuestCrashCheckpoint.PathFor(GuestCrashCheckpoint.DirectoryPath, SteamUser.GetSteamID().m_SteamID, PeerId);

    private void StartCrashRecovery()
    {
        crashDeadline = Time.realtimeSinceStartup + 30f;
        if (!isHost)
        {
            var path = CrashCheckpointPath();
            crashRead = Task.Run(() => GuestCrashCheckpoint.Read(path));
        }
    }

    private void ClearCrashRecovery()
    {
        crashRead = null;
        awaitingCrashAck = null;
        crashDeadline = 0f;
        crashMatchInWindow = null;
    }

    private void PumpCrashRecovery()
    {
        if (!HasCompatiblePeer || crashDeadline == 0f)
            return;
        if (Time.realtimeSinceStartup >= crashDeadline)
        {
            ClearCrashRecovery();
            return;
        }
        try
        {
            if (crashRead is { IsCompleted: true } read)
            {
                crashRead = null;
                var report = read.GetAwaiter().GetResult();
                if (report != null && SendPacket(report.Bytes, report.Bytes.Length, CrashDiagnosticsChannel, null))
                    awaitingCrashAck = report;
                else
                    crashDeadline = 0f;
            }
            if (isHost || awaitingCrashAck != null)
                DrainDiagnosticsChannel(CrashDiagnosticsChannel);
        }
        catch (Exception error)
        {
            ClearCrashRecovery();
            log.LogWarning($"Co-op crash report recovery failed: {error.Message}");
        }
    }

    private void AcceptCrashDiagnostics(byte[] bytes)
    {
        if (crashDeadline == 0f)
            return;
        if (!isHost)
        {
            var pending = awaitingCrashAck;
            if (pending == null || bytes.Length != 32 || Encoding.ASCII.GetString(bytes) != pending.Match)
                return;
            ClearCrashRecovery();
            _ = Task.Run(() =>
            {
                try
                {
                    GuestCrashCheckpoint.Discard(pending.Path, pending.Match);
                }
                catch (Exception error)
                {
                    log.LogWarning($"Co-op crash checkpoint could not be cleared after delivery: {error.Message}");
                }
            });
            log.LogInfo("Co-op host acknowledged the recovered crash diagnostics.");
            return;
        }
        if (GuestDiagnostics.ReadMatch(bytes) is not { } match || crashMatchInWindow != null && crashMatchInWindow != match
            || GuestDiagnostics.Decode(match, bytes) is not { } report)
            return;
        crashMatchInWindow = match;
        var key = (PeerId, match);
        if (lastCrashReceived != key)
        {
            log.LogInfo($"Co-op guest recovered crash diagnostics (previous session exited unexpectedly)\n{report}");
            lastCrashReceived = key;
        }
        var receipt = Encoding.ASCII.GetBytes(match);
        if (SendPacket(receipt, receipt.Length, CrashDiagnosticsChannel, null))
            crashDeadline = 0f;
    }
}
