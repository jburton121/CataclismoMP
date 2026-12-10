using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CataclismoMP;

public sealed partial class SteamLobby : MonoBehaviour
{
    private const string CompatibilityKey = "cataclismomp-build";
    private const string LiveSkirmishKey = "cataclismomp-live-skirmish";
    private const int Channel = 217;
    private const int MotionChannel = 218;
    private const int FogChannel = 219;
    private ManualLogSource log;
    private string compatibility;
    private string status = "";
    private CSteamID lobby;
    private CSteamID peer;
    private CSteamID invitedHost;
    private SteamAPICall_t pending;
    private bool isHost;
    private bool compatible;
    private bool wantsRejoin;
    private bool liveSkirmishListed;
    private bool guestReloadRequested, guestReloading;
    private float guestReloadDeadline;
    private float nextProbe;
    private float nextHello;
    private float helloDeadline;
    private float nextSendWarning;
    private float nextAccept;
    private float nextRejoinRequest;
    private Callback<GameLobbyJoinRequested_t> invite;
    private CallResult<LobbyCreated_t> createResult;
    private CallResult<LobbyEnter_t> joinResult;
    private Il2CppStructArray<IntPtr> incoming;

    public SteamLobby(IntPtr pointer) : base(pointer) { }

    internal bool HasCompatiblePeer => compatible && peer.m_SteamID != 0;
    internal bool IsHost => isHost;
    internal ulong PeerId => peer.m_SteamID;
    internal bool CanResyncGuest => !isHost && HasCompatiblePeer && SkirmishSync.IsGuestPlaying;
    internal Rect InGameStatusArea => new(24, 128, 475,
        (GameHooks.TraceGameplay && !isHost && HasCompatiblePeer ? 146 : 118) + (CanResyncGuest ? 28 : 0));
    internal int ReliableSendFailures { get; private set; }
    internal int ControlPacketLimit => snapshotCapture == null ? 512 : 485;
    private List<string> snapshotCapture;
    private bool snapshotCaptureFailed;

    [HideFromIl2Cpp]
    internal void Configure(ManualLogSource logger, string fingerprint)
    {
        log = logger;
        compatibility = fingerprint;
        SkirmishSync.Attach(this);
        if (GameHooks.TraceGameplay)
            StartCoroutine(HorrorVisuals.ObserveFrames().WrapToIl2Cpp());
    }

    private void OnGUI()
    {
        if (log == null || !SteamManager.Initialized || (!IsMenu() && !SkirmishSync.IsActive))
            return;
        var showVisualTest = GameHooks.TraceGameplay && !IsHost && HasCompatiblePeer;
        var showCheats = SkirmishOrders.CanUseHostCheats;
        GUILayout.BeginArea(IsMenu() ? new Rect(24, 24, 475, showVisualTest ? 146 : 118) : InGameStatusArea, GUI.skin.box);
        try
        {
            if (IsMenu() && lobby.m_SteamID == 0 && pending.m_SteamAPICall == 0 && GUILayout.Button("Host Co-op"))
            {
                Host();
            }
            if (lobby.m_SteamID != 0)
            {
                if (isHost && (IsMenu() || SkirmishSync.CanInviteReconnect)
                    && GUILayout.Button("Invite a Steam friend"))
                    SteamFriends.ActivateGameOverlayInviteDialog(lobby);
                if (!isHost && IsMenu() && HasCompatiblePeer && liveSkirmishListed
                    && GUILayout.Button("Rejoin live Skirmish"))
                {
                    wantsRejoin = true;
                    nextRejoinRequest = 0;
                }
                if (IsMenu() && GUILayout.Button("Leave lobby"))
                    Leave();
            }
            if (SkirmishSync.GuestClockStatus is { } hostClock)
                GUILayout.Label(hostClock);
            if (!IsMenu() && SkirmishWaveHud.Status(HasCompatiblePeer) is { } wave)
                GUILayout.Label(wave);
            if (status.Length > 0)
                GUILayout.Label(status);
            DrawGuestDiagnostics();
            if (CanResyncGuest && !guestReloadRequested && !guestReloading && GUILayout.Button("Resync Match"))
                guestReloadRequested = true;
            if (showVisualTest && GUILayout.Button(HorrorVisuals.CorrectGuest ? "Use stock horror visuals (baseline)" : "Enable horror visual correction"))
                HorrorVisuals.ToggleCorrection();
            if (showCheats && GUILayout.Button("Host cheats"))
                SkirmishOrders.ToggleHostCheats();
        }
        finally
        {
            GUILayout.EndArea();
        }
        if (showCheats)
            SkirmishOrders.DrawHostCheats();
    }

    private void Update()
    {
        if (log == null || !SteamManager.Initialized)
            return;
        CombatEffects.PumpHost();
        try
        {
            if (Time.realtimeSinceStartup >= nextProbe)
            {
                nextProbe = Time.realtimeSinceStartup + 0.25f;
                if (incoming == null)
                    InitializeInbox();
                if (lobby.m_SteamID != 0)
                {
                    ExchangeHello();
                    if (!isHost)
                        liveSkirmishListed = SteamMatchmaking.GetLobbyData(lobby, LiveSkirmishKey) == "1";
                }
                if (SkirmishSync.IsActive)
                    wantsRejoin = false;
                PumpGuestReload();
                if (wantsRejoin && !isHost && HasCompatiblePeer && !SkirmishSync.IsActive && IsMenu()
                    && Time.realtimeSinceStartup >= nextRejoinRequest)
                {
                    nextRejoinRequest = Time.realtimeSinceStartup + 2f;
                    Send("rejoin-request");
                }
                SkirmishSync.Update();
                ReceiveGuestDiagnostics();
                PumpCrashRecovery();
            }
            else if (compatible)
                DrainPeer();
            SkirmishSync.TickFog();
            SkirmishWorld.SendAnimations();
        }
        catch (Exception error)
        {
            pending = default;
            Leave($"Steam lobby error: {error.Message}");
        }
    }

    private void PumpGuestReload()
    {
        if (guestReloadRequested)
        {
            guestReloadRequested = false;
            try
            {
                if (!CanResyncGuest || !SkirmishSync.TryReloadGuest())
                    return;
                guestReloading = true;
                guestReloadDeadline = Time.realtimeSinceStartup + 60f;
            }
            catch (Exception error)
            {
                SetStatus($"Could not reload the guest scene: {error.Message}");
                return;
            }
        }
        if (!guestReloading)
            return;
        if (!HasCompatiblePeer || Time.realtimeSinceStartup >= guestReloadDeadline)
        {
            guestReloading = false;
            SetStatus("Resync could not reach the main menu. Rejoin the host from the Steam lobby.");
        }
        else if (!SkirmishSync.IsActive && IsMenu() && SkirmishSync.StockMenuReady())
        {
            guestReloading = false;
            wantsRejoin = true;
            nextRejoinRequest = 0;
        }
    }

    private void LateUpdate()
    {
        SkirmishWorld.PruneGuestStock();
        SkirmishSync.ApplySnapshotTransfer();
        if (!SkirmishSync.WaitingForSnapshotRows)
        {
            SkirmishWorld.Present();
            SkirmishWorld.PresentRallyMarkers();
            SkirmishWorld.PresentWorkerAssignments();
        }
        SkirmishOrders.PresentGuestRebuild();
        SkirmishPauseHud.Present();
        SkirmishWorld.SamplePerformance();
    }

    private void InitializeInbox()
    {
        incoming = new Il2CppStructArray<IntPtr>(64);
        try
        {
            invite = Callback<GameLobbyJoinRequested_t>.Create((Action<GameLobbyJoinRequested_t>)OnInvite);
        }
        catch (Exception error)
        {
            log.LogWarning($"Live Steam invite callback unavailable: {error.Message}");
        }
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "+connect_lobby");
        if (index >= 0 && index + 1 < arguments.Length
            && ulong.TryParse(arguments[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var lobbyId))
            Join(new CSteamID(lobbyId));
    }

    private void OnInvite(GameLobbyJoinRequested_t request)
    {
        if (!IsMenu())
            return;
        if (!isHost && request.m_steamIDLobby == lobby && lobby.m_SteamID != 0)
        {
            wantsRejoin = true;
            nextRejoinRequest = 0;
        }
        else
            Join(request.m_steamIDLobby);
    }

    private void Host()
    {
        try
        {
            createResult ??= CallResult<LobbyCreated_t>.Create((Action<LobbyCreated_t, bool>)OnCreated);
            pending = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, 2);
            if (pending.m_SteamAPICall != 0)
                createResult.Set(pending);
            SetStatus(pending.m_SteamAPICall == 0 ? "Steam refused to create a lobby" : "Creating private lobby");
        }
        catch (Exception error)
        {
            pending = default;
            SetStatus($"Steam lobby creation error: {error.Message}");
        }
    }

    private void Join(CSteamID requestedLobby)
    {
        if (pending.m_SteamAPICall != 0 || requestedLobby.m_SteamID == 0 || requestedLobby == lobby)
            return;
        Leave();
        try
        {
            joinResult ??= CallResult<LobbyEnter_t>.Create((Action<LobbyEnter_t, bool>)OnJoined);
            pending = SteamMatchmaking.JoinLobby(requestedLobby);
            if (pending.m_SteamAPICall != 0)
                joinResult.Set(pending);
            SetStatus(pending.m_SteamAPICall == 0 ? "Steam refused the lobby request" : "Joining private lobby");
        }
        catch (Exception error)
        {
            pending = default;
            SetStatus($"Steam lobby join error: {error.Message}");
        }
    }

    private void OnCreated(LobbyCreated_t result, bool failed)
    {
        pending = default;
        if (failed || result.m_eResult != EResult.k_EResultOK || result.m_ulSteamIDLobby == 0)
        {
            SetStatus($"Steam could not create the lobby: {result.m_eResult}");
            return;
        }

        lobby = new CSteamID(result.m_ulSteamIDLobby);
        isHost = true;
        if (SteamMatchmaking.SetLobbyData(lobby, CompatibilityKey, compatibility))
            SetStatus("Private two-player lobby created");
        else
            Leave("Steam refused the lobby build fingerprint");
    }

    private void OnJoined(LobbyEnter_t result, bool failed)
    {
        pending = default;
        if (failed || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess
            || result.m_ulSteamIDLobby == 0)
        {
            SetStatus($"Steam denied entry to the lobby: {(EChatRoomEnterResponse)result.m_EChatRoomEnterResponse}");
            return;
        }

        lobby = new CSteamID(result.m_ulSteamIDLobby);
        invitedHost = SteamMatchmaking.GetLobbyOwner(lobby);
        wantsRejoin = true;
        if (SteamMatchmaking.GetLobbyData(lobby, CompatibilityKey) == compatibility)
            SetStatus("Private lobby joined. Checking connection");
        else
            Leave("Host game build or mod protocol differs");
    }

    private void ExchangeHello()
    {
        var local = SteamUser.GetSteamID();
        CSteamID member = default;
        if (SteamMatchmaking.GetNumLobbyMembers(lobby) == 2)
        {
            var first = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 0);
            member = first == local ? SteamMatchmaking.GetLobbyMemberByIndex(lobby, 1) : first;
        }
        if (member.m_SteamID != 0 && (isHost ? !SkirmishSync.IsInvitedGuest(member.m_SteamID) : member != invitedHost))
            member = default;
        if (member != peer)
        {
            if (peer.m_SteamID != 0)
                SkirmishSync.PeerLost();
            ClosePeer();
            peer = member;
            helloDeadline = Time.realtimeSinceStartup + 15;
            SetStatus(peer.m_SteamID == 0
                ? SkirmishSync.CanInviteReconnect ? "Guest disconnected. The host match is still running." : "Waiting for the second player"
                : "Checking Steam peer connection");
        }
        if (peer.m_SteamID == 0)
            return;
        if (Time.realtimeSinceStartup >= nextAccept)
        {
            nextAccept = Time.realtimeSinceStartup + 2f;
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(peer);
            SteamNetworkingMessages.AcceptSessionWithUser(ref identity);
        }

        var sessionFingerprint = DrainPeer();

        if (!compatible && Time.realtimeSinceStartup >= nextHello)
        {
            nextHello = Time.realtimeSinceStartup + 2;
            if (Time.realtimeSinceStartup >= helloDeadline && status == "Checking Steam peer connection")
                SetStatus("Steam peer did not respond. Check the connection and mod on both PCs.");
            Send("hello " + sessionFingerprint);
        }
    }

    private string DrainPeer()
    {
        var fingerprint = FormattableString.Invariant($"{lobby.m_SteamID}/{compatibility}");
        DrainChannel(Channel, fingerprint);
        if (compatible)
        {
            DrainChannel(MotionChannel, fingerprint);
            DrainChannel(FogChannel, fingerprint);
        }
        return fingerprint;
    }

    private void DrainChannel(int channel, string sessionFingerprint)
    {
        var count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, incoming, incoming.Length);
        var maxLength = channel == FogChannel ? SkirmishFog.MaxPacketBytes : 512;
        for (var i = 0; i < count; i++)
        {
            var pointer = incoming[i];
            try
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(pointer);
                if (message.m_identityPeer.GetSteamID() != peer || message.m_cbSize < 1 || message.m_cbSize > maxLength
                    || (channel == FogChannel && isHost))
                    continue;
                var bytes = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                if (channel == FogChannel)
                {
                    SkirmishSync.ReceiveFog(bytes);
                    continue;
                }
                var value = Encoding.ASCII.GetString(bytes);
                if (channel == MotionChannel)
                {
                    if (compatible && (value.StartsWith("match units ", StringComparison.Ordinal)
                        || value.StartsWith("match fx ", StringComparison.Ordinal)
                        || value.StartsWith("match work ", StringComparison.Ordinal)))
                        SkirmishSync.Receive(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    continue;
                }
                if (value == "hello " + sessionFingerprint)
                    Send("ack " + sessionFingerprint);
                else if (value == "ack " + sessionFingerprint && !compatible)
                {
                    compatible = true;
                    SetStatus("Peer handshake verified");
                    StartCrashRecovery();
                }
                else if (compatible && isHost && value == "rejoin-request")
                    SkirmishSync.RequestReconnect();
                else if (compatible && !isHost && value == "rejoin-ended")
                {
                    wantsRejoin = false;
                    SetStatus("The host’s Skirmish has ended.");
                }
                else if (compatible && value.StartsWith("match ", StringComparison.Ordinal))
                    SkirmishSync.Receive(value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                else if (!value.EndsWith(sessionFingerprint, StringComparison.Ordinal))
                {
                    SetStatus("Peer game build or mod protocol differs");
                }
            }
            finally
            {
                SteamNetworkingMessage_t.Release(pointer);
            }
        }
    }

    [HideFromIl2Cpp]
    internal bool Send(string message, bool reliable = true)
    {
        if (snapshotCapture != null)
        {
            if (!reliable)
                return true;
            // Leave room for the snapshot row number and pass number.
            if (message.Length > ControlPacketLimit || snapshotCapture.Count >= SkirmishSync.SnapshotRowLimit
                || !message.StartsWith("match ", StringComparison.Ordinal))
            {
                snapshotCaptureFailed = true;
                return false;
            }
            snapshotCapture.Add(message);
            return true;
        }
        var bytes = Encoding.ASCII.GetBytes(message);
        System.Diagnostics.Debug.Assert(bytes.Length <= 512);
        var sent = bytes.Length <= 512 && SendPacket(bytes, bytes.Length, reliable ? Channel : MotionChannel, message);
        if (reliable && !sent)
            ++ReliableSendFailures;
        return sent;
    }

    [HideFromIl2Cpp]
    internal bool CaptureSnapshot(List<string> packets, Func<bool> capture)
    {
        snapshotCapture = packets;
        snapshotCaptureFailed = false;
        try
        {
            return capture() && !snapshotCaptureFailed;
        }
        finally
        {
            snapshotCapture = null;
        }
    }

    [HideFromIl2Cpp]
    internal bool SendFog(byte[] bytes, int length) =>
        isHost && HasCompatiblePeer && length <= SkirmishFog.MaxPacketBytes && SendPacket(bytes, length, FogChannel, null);

    [HideFromIl2Cpp]
    private bool SendPacket(byte[] bytes, int length, int channel, string message)
    {
        if (peer.m_SteamID == 0)
            return false;
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID(peer);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var flags = channel switch
            {
                MotionChannel => Constants.k_nSteamNetworkingSend_UnreliableNoDelay,
                FogChannel or DiagnosticsChannel or CrashDiagnosticsChannel => Constants.k_nSteamNetworkingSend_ReliableNoNagle,
                _ => Constants.k_nSteamNetworkingSend_Reliable
            };
            if (channel is not (DiagnosticsChannel or CrashDiagnosticsChannel))
                flags |= Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
            var result = SteamNetworkingMessages.SendMessageToUser(ref identity, pinned.AddrOfPinnedObject(), (uint)length, flags, channel);
            if (channel is not (MotionChannel or DiagnosticsChannel or CrashDiagnosticsChannel)
                && result != EResult.k_EResultOK && Time.realtimeSinceStartup >= nextSendWarning)
            {
                nextSendWarning = Time.realtimeSinceStartup + 3f;
                if (channel == FogChannel)
                    log.LogWarning($"Co-op fog send failed: {result}.");
                else
                    log.LogWarning($"Co-op control send failed ({message.Split(' ', 3)[1]}): {result}.");
            }
            return result == EResult.k_EResultOK;
        }
        finally
        {
            pinned.Free();
        }
    }

    private void ClosePeer()
    {
        CancelGuestDiagnostics();
        ClearCrashRecovery();
        guestReloadRequested = guestReloading = false;
        expectedDiagnosticMatch = null;
        finishedDiagnosticMatch = null;
        if (peer.m_SteamID != 0)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(peer);
            SteamNetworkingMessages.CloseSessionWithUser(ref identity);
        }
        peer = default;
        compatible = false;
        nextRejoinRequest = 0;
        nextHello = 0;
        nextAccept = 0;
    }

    private void Leave(string message = "")
    {
        SkirmishSync.PeerLost();
        ClosePeer();
        if (lobby.m_SteamID != 0)
            SteamMatchmaking.LeaveLobby(lobby);
        lobby = default;
        invitedHost = default;
        wantsRejoin = liveSkirmishListed = false;
        isHost = false;
        SetStatus(message);
    }

    private void OnDestroy()
    {
        CancelGuestDiagnostics();
        if (log != null && SteamManager.Initialized)
            Leave();
        invite?.Dispose();
        createResult?.Dispose();
        joinResult?.Dispose();
    }

    [HideFromIl2Cpp]
    internal void SetStatus(string message)
    {
        if (status == message)
            return;
        status = message;
        if (message.Length > 0)
            log.LogInfo(message);
    }

    [HideFromIl2Cpp]
    internal void ListLiveSkirmish(bool active)
    {
        if (!isHost || lobby.m_SteamID == 0)
            return;
        try
        {
            if (!SteamMatchmaking.SetLobbyData(lobby, LiveSkirmishKey, active ? "1" : "0"))
                log.LogWarning("Steam could not update the live Skirmish listing.");
        }
        catch (Exception error)
        {
            log.LogWarning($"Steam could not update the live Skirmish listing: {error.Message}");
        }
    }

    internal static bool IsMenu() => SceneManager.GetActiveScene().name.Contains("MainMenu", StringComparison.OrdinalIgnoreCase);
}
