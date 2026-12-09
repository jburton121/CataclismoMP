using System.Globalization;
using BepInEx.Logging;
using DigitalSun.Castle;
using DigitalSun.Castle.EnemyManagement;
using DigitalSun.Castle.UI;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static class SkirmishWaveHud
{
    private enum Phase { Waiting, Countdown, Active, Finished }

    private readonly record struct WaveState(int Sequence, Phase Phase, int Wave, int Indicator, bool Highlight,
        float Remaining, float Rate, Quaternion Dial);

    private static ManualLogSource log;
    private static GenericEnemyMasterMind hostWaves;
    private static TimeInfoPanelController hostPanel;
    private static WaveState state;
    private static double sampledAt, nextSend, nextTrace;
    private static int hudReadDepth;
    private static bool warned;

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        Patch(typeof(TimeInfoPanelController), nameof(TimeInfoPanelController.Update), [], after: nameof(ShowDial));
        Patch(typeof(TimeInfoWavesSubsectionController), nameof(TimeInfoWavesSubsectionController.UpdateWaveDisplay), [],
            before: nameof(BeginHudRead), finallyWith: nameof(EndHudRead));
        Patch(typeof(GenericEnemyMasterMind), nameof(GenericEnemyMasterMind.GetCurrentWaveIndexAndState),
            [typeof(bool).MakeByRefType()], before: nameof(ReadIndicator));
        Patch(typeof(TimeInfoPanelController), nameof(TimeInfoPanelController.OnTriggerNextWaveOrAnticipation),
            [typeof(bool)], before: nameof(HostWaveControls));
        Patch(typeof(TimeInfoPanelController), nameof(TimeInfoPanelController.SkipToNextEvent), [], before: nameof(HostWaveControls));
        Patch(typeof(TimeInfoPlayPauseSubsectionController), nameof(TimeInfoPlayPauseSubsectionController.OnSkipToNextEventButtonClicked),
            [], before: nameof(HostWaveControls));
        Patch(typeof(TriggerWavePanelController), nameof(TriggerWavePanelController.ButtonTriggerWave), [],
            before: nameof(HostWaveControls));

        void Patch(Type owner, string name, Type[] args, string before = null, string after = null, string finallyWith = null)
        {
            var method = AccessTools.DeclaredMethod(owner, name, args);
            if (method == null || method.IsStatic)
                throw new MissingMethodException(owner.FullName, name);
            harmony.Patch(method, prefix: before == null ? null : new HarmonyMethod(typeof(SkirmishWaveHud), before),
                postfix: after == null ? null : new HarmonyMethod(typeof(SkirmishWaveHud), after),
                finalizer: finallyWith == null ? null : new HarmonyMethod(typeof(SkirmishWaveHud), finallyWith));
        }
    }

    internal static void Publish(SteamLobby connection, string match, TimeManager clock)
    {
        var now = Time.realtimeSinceStartupAsDouble;
        if (now < nextSend || clock == null)
            return;
        nextSend = now + 0.25d;
        try
        {
            if (hostWaves == null)
                hostWaves = Object.FindFirstObjectByType<GenericEnemyMasterMind>();
            if (hostWaves == null || !hostWaves.IsInitialized || hostWaves.GetTotalWavesAmount() <= 0)
                return;

            var indicator = hostWaves.GetCurrentWaveIndexAndState(out var highlight);
            var next = hostWaves.GetNextEnemyWave();
            var phase = hostWaves.WaveInProgress ? Phase.Active : hostWaves.AreAllWavesFinished ? Phase.Finished
                : next != null ? Phase.Countdown : Phase.Waiting;
            var wave = phase == Phase.Active ? hostWaves.GetLastTriggeredWaveIndex() : hostWaves.GetNextWaveIndex();
            var remaining = phase == Phase.Countdown ? MathF.Max(0f, next.waveTime - clock.GetEconomyTimeSeconds()) : 0f;
            var rate = phase == Phase.Countdown && !clock.IsEconomyTimePaused() ? Time.timeScale : 0f;
            var dial = hostPanel != null && hostPanel.dayNightImage != null ? hostPanel.dayNightImage.localRotation : default;
            var sample = new WaveState(state.Sequence + 1, phase, wave, indicator, highlight, remaining, rate, dial);
            var message = FormattableString.Invariant(
                $"match wave-hud {match} {sample.Sequence} {(int)phase} {wave} {indicator} {(highlight ? 1 : 0)} {remaining:R} {rate:R} {dial.x:R} {dial.y:R} {dial.z:R} {dial.w:R}");
            if (connection.Send(message))
                SetState(sample, now, false);
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    internal static void Receive(string[] parts)
    {
        if (!TryRead(parts, out var sample) || sample.Sequence <= state.Sequence)
            return;
        var refresh = state.Sequence == 0 || state.Indicator != sample.Indicator || state.Highlight != sample.Highlight;
        SetState(sample, Time.realtimeSinceStartupAsDouble, true);
        if (!refresh || !SkirmishSync.IsGuestPlaying)
            return;
        try
        {
            foreach (var hud in Object.FindObjectsByType<TimeInfoWavesSubsectionController>(FindObjectsSortMode.None))
                if (hud != null && hud._masterMind != null)
                    hud.UpdateWaveDisplay();
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    private static bool TryRead(string[] parts, out WaveState sample)
    {
        sample = default;
        if (parts.Length != 14 || !SkirmishOrders.Integer(parts[3], out var sequence) || sequence <= 0
            || !SkirmishOrders.Integer(parts[4], out var phase) || phase is < (int)Phase.Waiting or > (int)Phase.Finished
            || !SkirmishOrders.Integer(parts[5], out var wave) || wave < -1
            || !SkirmishOrders.Integer(parts[6], out var indicator) || indicator < -1 || parts[7] is not ("0" or "1")
            || !SkirmishOrders.Scalar(parts[8], out var remaining) || remaining is < 0f or > int.MaxValue
            || !SkirmishOrders.Scalar(parts[9], out var rate) || rate is < 0f or > 100f
            || !SkirmishOrders.Scalar(parts[10], out var x) || !SkirmishOrders.Scalar(parts[11], out var y)
            || !SkirmishOrders.Scalar(parts[12], out var z) || !SkirmishOrders.Scalar(parts[13], out var w))
            return false;
        var length = x * x + y * y + z * z + w * w;
        if (length != 0f && length is < 0.99f or > 1.01f)
            return false;
        sample = new WaveState(sequence, (Phase)phase, wave, indicator, parts[7] == "1", remaining, rate,
            new Quaternion { x = x, y = y, z = z, w = w });
        return true;
    }

    private static void SetState(WaveState sample, double now, bool guest)
    {
        var changed = state.Sequence == 0 || state.Phase != sample.Phase || state.Wave != sample.Wave
            || state.Highlight != sample.Highlight || (state.Rate == 0f) != (sample.Rate == 0f);
        state = sample;
        sampledAt = now;
        if (changed || GameHooks.TraceGameplay && now >= nextTrace)
        {
            nextTrace = now + 5d;
            log.LogInfo(FormattableString.Invariant($"Co-op {(guest ? "guest" : "host")} wave HUD seq={sample.Sequence} phase={sample.Phase} index={sample.Wave} indicator={sample.Indicator} highlight={sample.Highlight} remaining={sample.Remaining:F3} rate={sample.Rate:R}."));
        }
    }

    internal static string Status(bool connected)
    {
        if (state.Sequence == 0)
            return null;
        var wave = (long)state.Wave + 1;
        return state.Phase switch
        {
            Phase.Countdown => CountdownLabel(wave, state.Remaining, connected ? state.Rate : 0f,
                Time.realtimeSinceStartupAsDouble - sampledAt),
            Phase.Active => wave > 0 ? $"Wave {wave} active" : "Wave active",
            Phase.Finished => "All waves complete",
            _ => "Waiting for next wave"
        };
    }

    private static string CountdownLabel(long wave, float remaining, float rate, double elapsed)
    {
        var seconds = (long)Math.Ceiling(Math.Max(0d, remaining - rate * Math.Clamp(elapsed, 0d, 0.75d)));
        var timer = $"{seconds / 60}:{seconds % 60:00}";
        return wave > 0 ? $"Wave {wave} in {timer}" : $"Next wave in {timer}";
    }

    private static void ShowDial(TimeInfoPanelController __instance)
    {
        if (!SkirmishSync.IsActive)
            return;
        if (!SkirmishSync.IsGuestMatch)
            hostPanel = __instance;
        else if (state.Sequence != 0 && __instance.dayNightImage != null
            && (state.Dial.x != 0f || state.Dial.y != 0f || state.Dial.z != 0f || state.Dial.w != 0f))
            __instance.dayNightImage.localRotation = state.Dial;
    }

    private static void BeginHudRead(out bool __state)
    {
        __state = SkirmishSync.IsGuestPlaying && state.Sequence != 0;
        if (__state)
            hudReadDepth++;
    }

    private static void EndHudRead(bool __state)
    {
        if (__state && hudReadDepth > 0)
            hudReadDepth--;
    }

    private static bool ReadIndicator(ref bool __0, ref int __result)
    {
        if (hudReadDepth == 0)
            return true;
        __0 = state.Highlight;
        __result = state.Indicator;
        return false;
    }

    private static bool HostWaveControls() => !SkirmishSync.IsGuestPlaying;

    private static void Warn(Exception error)
    {
        if (warned)
            return;
        warned = true;
        log.LogWarning($"Co-op wave HUD: {error.Message}");
    }

    internal static void Clear()
    {
        hostWaves = null;
        hostPanel = null;
        state = default;
        sampledAt = nextSend = nextTrace = 0d;
        hudReadDepth = 0;
        warned = false;
    }
}
