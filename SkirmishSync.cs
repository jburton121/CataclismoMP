using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BepInEx.Logging;
using DigitalSun.Castle;
using DigitalSun.Castle.Macro;
using DigitalSun.Castle.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CataclismoMP;

internal static partial class SkirmishSync
{
    private static ManualLogSource log;
    private static SteamLobby connection;
    private static string match;
    private static string localTerrain;
    private static string remoteTerrain;
    private static bool guest;
    private static bool loadingGuest;
    private static LevelManager level;
    private static float nextSample;
    private static int samples;
    private static SetRunInBackground setRunInBackground;
    private static bool restoreBackgroundSetting;
    private static bool? hostPaused;
    private static float lastHostControl;
    private static float nextPing;
    private static bool hostUpdatesStalled;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetRunInBackground([MarshalAs(UnmanagedType.I1)] bool enabled);

    internal static bool IsGuestMatch => guest;
    internal static bool IsGuestPlaying => guest && level != null;
    internal static string GuestDiagnosticsMatch => IsGuestPlaying && !guestDetached ? match : null;
    internal static bool ShowGuestPause => IsGuestPlaying && connection is { HasCompatiblePeer: true }
        && !hostUpdatesStalled && hostPaused == true;
    internal static bool IsActive => match != null;
    internal static string MapKey { get; private set; }
    internal static string GuestClockStatus => !IsGuestPlaying ? null
        : !connection.HasCompatiblePeer || guestDetached ? "Host connection lost"
        : hostUpdatesStalled ? "Waiting for host updates"
        : hostPaused switch { true => "Host paused", false => "Host running", null => null };

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        Patch(typeof(MainMenuUIController), nameof(MainMenuUIController.RequestPlayNewSkirmish),
            [typeof(SkirmishScenario), typeof(DifficultyType)], before: nameof(StartStockSkirmish));
        Patch(typeof(MainMenuUIController), nameof(MainMenuUIController.RequestPlayLoadSkirmish),
            [typeof(SkirmishScenario), typeof(DifficultyType)], before: nameof(StartSavedSkirmish));
        Patch(typeof(LevelManager), nameof(LevelManager.SetLevelReadyToBePlayed), [], after: nameof(LevelReady));
        Patch(typeof(LevelManager), nameof(LevelManager.OnDestroy), [], before: nameof(LevelClosing));
        Patch(typeof(TimeManager), nameof(TimeManager.ChangeTimeState),
            [typeof(TimeState), typeof(bool), typeof(bool)], before: nameof(KeepGuestPaused));
        SkirmishWaveHud.Install(harmony, logger);
        SkirmishObjective.Install(harmony, logger);
        SkirmishFog.Install(harmony, logger);

        void Patch(Type owner, string name, Type[] args, string before = null, string after = null)
        {
            var method = AccessTools.DeclaredMethod(owner, name, args);
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                throw new MissingMethodException(owner.FullName, name);
            harmony.Patch(method, before == null ? null : new HarmonyMethod(typeof(SkirmishSync), before),
                after == null ? null : new HarmonyMethod(typeof(SkirmishSync), after));
        }
    }

    internal static void Attach(SteamLobby lobby) => connection = lobby;

    internal static void PeerLost()
    {
        if (match == null)
            return;
        if (guest)
        {
            hostPaused = null;
            guestDetached = true;
            SkirmishOrders.SuspendGuestOrders();
            connection.SetStatus("Host disconnected. Return to the main menu to rejoin.");
        }
        else
            SuspendHostPeer();
    }

    private static bool StartStockSkirmish(SkirmishScenario __0, DifficultyType __1)
    {
        if (loadingGuest)
            return true;
        pendingSavedSkirmish = null;
        if (connection == null || !connection.HasCompatiblePeer)
            return true;
        if (!connection.IsHost)
        {
            connection.SetStatus("The host chooses the co-op Skirmish.");
            return false;
        }

        var key = __0?.scenarioNameKey;
        if (!IsMapKey(key))
        {
            connection.SetStatus("Choose a stock Skirmish for co-op.");
            return false;
        }

        match = Guid.NewGuid().ToString("N");
        MapKey = key;
        boundGuest = connection.PeerId;
        hostDifficulty = (int)__1;
        var command = FormattableString.Invariant($"match start {match} {key} {(int)__1}");
        if (!connection.Send(command))
        {
            ClearMatch();
            connection.SetStatus("Steam could not send the Skirmish to the guest.");
            return false;
        }
        EnableBackgroundHost();
        connection.SetStatus($"Loading shared Skirmish {key} ({__1})");
        return true;
    }

    private static void EnableBackgroundHost()
    {
        if (Application.runInBackground)
        {
            log.LogInfo("Unity background simulation was already enabled for the co-op host.");
            return;
        }
        // The shipped managed bindings include only the getter.
        var setter = IL2CPP.il2cpp_resolve_icall("UnityEngine.Application::set_runInBackground");
        if (setter == IntPtr.Zero)
        {
            log.LogWarning("Could not enable background simulation for the co-op host.");
            return;
        }
        setRunInBackground ??= Marshal.GetDelegateForFunctionPointer<SetRunInBackground>(setter);
        setRunInBackground(true);
        restoreBackgroundSetting = Application.runInBackground;
        if (restoreBackgroundSetting)
            log.LogInfo("Enabled background simulation for the co-op host.");
        else
            log.LogWarning("Unity did not enable background simulation for the co-op host.");
    }

    internal static bool Receive(string[] parts)
    {
        if (parts is not { Length: >= 3 } || parts[0] != "match")
            return false;
        if (!Guid.TryParseExact(parts[2], "N", out _))
            return true;
        if (parts[1] is "start" or "rejoin" && parts.Length == 5 && !connection.IsHost && match == null && SteamLobby.IsMenu())
        {
            LoadGuest(parts[2], parts[3], parts[4], parts[1] == "rejoin");
        }
        else if (parts[1] == "ready" && parts.Length == 4 && parts[2] == match
            && parts[3].Length == 64 && parts[3].All(Uri.IsHexDigit))
        {
            remoteTerrain = parts[3];
            CheckTerrain();
        }
        else if (parts[2] == match)
        {
            if (guest && parts[1] is not ("units" or "fx" or "anim" or "work"))
                lastHostControl = Time.realtimeSinceStartup;
            if (ReceiveSnapshotControl(parts) || ReceiveReconnect(parts))
                return true;
            if (parts[1] == "ping" && parts.Length == 3 && !guest)
                connection.Send($"match pong {match}");
            else if (parts[1] == "pong" && parts.Length == 3 && guest)
                return true;
            else if (guest && parts[1] == "clock" && parts.Length == 4 && parts[3] is "paused" or "running")
            {
                hostPaused = parts[3] == "paused";
                log.LogInfo($"Co-op guest sees host clock {parts[3]}.");
            }
            else if (guest && parts[1] == "diagnostics-end" && parts.Length == 3 && !guestDetached)
                connection.FinishGuestDiagnostics(match);
            else if (guest && parts[1] == "wave-hud")
                SkirmishWaveHud.Receive(parts);
            else if (guest && parts[1] == "objectives")
                SkirmishObjective.Receive(parts);
            else if (!guest && parts[1] == "fog-ok" && parts.Length == 4 && SkirmishOrders.Integer(parts[3], out var revision))
                SkirmishFog.Acknowledge(revision);
            else
                SkirmishOrders.Receive(parts);
        }
        return true;
    }

    internal static void TickFog()
    {
        if (level != null && localTerrain != null && localTerrain == remoteTerrain && (guest || HostCanPublish))
            SkirmishFog.Tick(connection, match, guest);
    }

    internal static void ReceiveFog(byte[] packet)
    {
        if (guest && level != null && localTerrain != null && localTerrain == remoteTerrain)
            SkirmishFog.Receive(connection, match, packet);
    }

    internal static void Update()
    {
        if (match == null || SteamLobby.IsMenu())
            return;
        if (level == null)
        {
            var candidate = UnityEngine.Object.FindObjectsByType<LevelManager>(FindObjectsSortMode.None)
                .FirstOrDefault(item => item.isLevelReadyToBePlayed);
            if (candidate != null)
                LevelReady(candidate);
        }
        if (level == null)
            return;
        TickReconnect();
        SkirmishOrders.Tick();
        var clock = level._timeManager;
        GameHooks.TraceWave(clock, guest);
        if (!guest)
        {
            if (HostCanPublish && reconnectStage == ReconnectStage.None)
            {
                SkirmishWaveHud.Publish(connection, match, clock);
                SkirmishObjective.Publish(connection, match);
                PublishHostClock(clock);
            }
            return;
        }

        if (clock.GetCurrentTimeState() != TimeState.Pause || Time.timeScale != 0f)
            clock.ChangeTimeState(TimeState.Pause, false, false);
        SkirmishObjective.RefreshGuest();
        var now = Time.realtimeSinceStartup;
        if (connection.HasCompatiblePeer && !guestDetached && now >= nextPing)
        {
            nextPing = now + 2f;
            connection.Send($"match ping {match}");
        }
        var stalled = connection.HasCompatiblePeer && now - lastHostControl > 6f;
        if (stalled != hostUpdatesStalled)
        {
            hostUpdatesStalled = stalled;
            log.LogInfo(stalled ? "Co-op guest stopped receiving host control updates."
                : "Co-op guest host control updates restored.");
        }
        if (samples < 3 && Time.realtimeSinceStartup >= nextSample)
        {
            ++samples;
            nextSample = Time.realtimeSinceStartup + 5f;
            log.LogInfo($"Co-op guest clock sample {samples}: state={clock.GetCurrentTimeState()} scale={Time.timeScale} ticks={clock.GetScaledGameTimeTicks()}");
        }
    }

    private static void LoadGuest(string id, string key, string value, bool rejoin)
    {
        if (!IsMapKey(key) || !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var difficulty)
            || !Enum.IsDefined(typeof(DifficultyType), difficulty))
            return;

        var scene = SceneManager.GetActiveScene().handle;
        var menu = Resources.FindObjectsOfTypeAll<MainMenuUIController>()
            .FirstOrDefault(item => item.gameObject.scene.handle == scene);
        var panel = Resources.FindObjectsOfTypeAll<MainMenu_SkirmishSubsectionPanelController>()
            .FirstOrDefault(item => item.gameObject.scene.handle == scene && item.skirmishScenarios != null);
        if (menu == null || panel == null)
        {
            connection.SetStatus("Guest could not find the stock Skirmish menu.");
            return;
        }

        foreach (var item in panel.skirmishScenarios.scenarios)
        {
            var scenario = item?.TryCast<SkirmishScenario>();
            if (scenario == null || scenario.scenarioNameKey != key)
                continue;

            match = id;
            MapKey = key;
            guest = true;
            guestRejoining = true;
            StartReconnectDeadline(loading: true);
            loadingGuest = true;
            try
            {
                if (menu.CurrentState == MainMenuUIController.States.IdleSection)
                    menu.RequestShowPlaySkirmishSection();
                if (menu.CurrentState != MainMenuUIController.States.SelectSkirmishToPlaySection)
                {
                    ClearMatch();
                    connection.SetStatus("Guest must be at the main menu or Skirmish list.");
                    return;
                }
                connection.SetStatus($"Loading shared Skirmish {key} ({(DifficultyType)difficulty})");
                menu.RequestPlayNewSkirmish(scenario, (DifficultyType)difficulty);
            }
            catch
            {
                ClearMatch();
                throw;
            }
            finally
            {
                loadingGuest = false;
            }
            return;
        }
        connection.SetStatus("Guest could not find the host's stock Skirmish.");
    }

    internal static bool StockMenuReady()
    {
        var scene = SceneManager.GetActiveScene().handle;
        return Resources.FindObjectsOfTypeAll<MainMenuUIController>().Any(item => item.gameObject.scene.handle == scene
            && item.CurrentState is MainMenuUIController.States.IdleSection or MainMenuUIController.States.SelectSkirmishToPlaySection)
            && Resources.FindObjectsOfTypeAll<MainMenu_SkirmishSubsectionPanelController>()
                .Any(item => item.gameObject.scene.handle == scene && item.skirmishScenarios != null);
    }

    internal static bool TryReloadGuest()
    {
        var menu = UnityEngine.Object.FindFirstObjectByType<PauseMenuController>(FindObjectsInactive.Include);
        var exit = AccessTools.DeclaredMethod(typeof(PauseMenuController), "ReturnToMainMenuScene", Type.EmptyTypes);
        if (!IsGuestPlaying || menu == null || exit == null)
        {
            connection.SetStatus("Resync could not find the stock scene transition. Rejoin from the main menu.");
            return false;
        }
        SkirmishOrders.SuspendGuestOrders();
        connection.SetStatus("Reloading the guest’s Skirmish. The host can keep playing.");
        exit.Invoke(menu, null);
        return true;
    }

    private static void KeepGuestPaused(ref TimeState __0)
    {
        if (guest && level != null)
            __0 = TimeState.Pause;
    }

    private static void LevelReady(LevelManager __instance)
    {
        if (level != null || (match == null && pendingSavedSkirmish == null))
            return;
        var restoredHost = match == null;
        try
        {
            if (restoredHost && !TryPrepareRestoredHost(__instance))
                return;
            level = __instance;
            if (guest)
                lastHostControl = Time.realtimeSinceStartup;
            GameHooks.BindCoopLevel(__instance);
            if (guest)
            {
                level._timeManager.ChangeTimeState(TimeState.Pause, false, false);
                SkirmishFog.BindGuest();
                SkirmishOrders.Begin(match, connection, isGuest: true, awaitSnapshot: true);
            }
            localTerrain = TerrainFingerprint(__instance);
            if (restoredHost)
            {
                StartRestoredHost();
                return;
            }
            if (!guest)
            {
                SkirmishOrders.Begin(match, connection, isGuest: false, awaitSnapshot: true);
                reconnectStage = ReconnectStage.Loading;
                StartReconnectDeadline();
            }
            if (!connection.Send($"match ready {match} {localTerrain}"))
                connection.SetStatus("Steam could not send Skirmish readiness.");
            log.LogInfo($"Co-op {(guest ? "guest" : "host")} ready. terrain={localTerrain} time={level._timeManager.GetCurrentTimeState()} ticks={level._timeManager.GetScaledGameTimeTicks()}");
            CheckTerrain();
        }
        catch (Exception error)
        {
            if (restoredHost)
                ClearMatch();
            connection.SetStatus($"Co-op level setup failed: {error.Message}");
        }
    }

    private static void CheckTerrain()
    {
        if (remoteTerrain == null || localTerrain == null)
            return;
        if (localTerrain != remoteTerrain)
        {
            connection.SetStatus("Skirmish terrain differs between host and guest.");
            return;
        }
        if (!guest)
        {
            if (reconnectStage == ReconnectStage.Loading && connection.Send($"match ready {match} {localTerrain}"))
            {
                SkirmishWorld.QueueStockAnchors();
                reconnectStage = ReconnectStage.Baseline;
                StartReconnectDeadline();
            }
            return;
        }
        if (guestRejoining)
            connection.SetStatus("Terrain verified. Restoring the live Skirmish.");
    }

    private static string TerrainFingerprint(LevelManager current)
    {
        var width = current.GetLevelWidth();
        var depth = current.GetLevelDepth();
        if (width is < 1 or > 1024 || depth is < 1 or > 1024)
            throw new InvalidOperationException($"Unexpected terrain dimensions {width} by {depth}");
        using var stream = new MemoryStream();
        using var data = new BinaryWriter(stream);
        data.Write(width);
        data.Write(depth);
        data.Write(current.GetLevelBorderSize());
        for (var x = 0; x < width; ++x)
        for (var z = 0; z < depth; ++z)
        {
            data.Write(current.GetGroundHeight(x, z));
            data.Write(current.GetRampType(x, z));
        }
        data.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    private static void LevelClosing(LevelManager __instance)
    {
        if (level != null && __instance.Pointer == level.Pointer)
        {
            if (guest && connection.HasCompatiblePeer)
                connection.Send($"match depart {match}");
            else if (!guest && connection.HasCompatiblePeer && SkirmishOrders.HasHostSession)
            {
                connection.ExpectGuestDiagnostics(match);
                connection.Send($"match diagnostics-end {match}");
                if (HostResynchronizing)
                    connection.Send($"match snapshot-abort {match}");
            }
            ClearMatch();
        }
    }

    private static void ClearMatch()
    {
        connection.CancelGuestDiagnostics();
        ClearSnapshotTransfer();
        if (match != null && !guest)
            connection.ListLiveSkirmish(false);
        if (restoreBackgroundSetting)
        {
            setRunInBackground(false);
            restoreBackgroundSetting = false;
        }
        match = null;
        MapKey = null;
        hostPaused = null;
        lastHostControl = nextPing = 0f;
        hostUpdatesStalled = false;
        localTerrain = null;
        remoteTerrain = null;
        guest = false;
        level = null;
        samples = 0;
        nextSample = 0;
        pendingSavedSkirmish = null;
        ClearReconnect();
        SkirmishWaveHud.Clear();
        SkirmishPauseHud.Clear();
        SkirmishObjective.Clear();
        SkirmishFog.Clear();
        SkirmishOrders.End();
    }

    private static bool IsMapKey(string key) => key is { Length: > 0 and <= 96 }
        && key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_' or '-' or '/' or '.');
}
