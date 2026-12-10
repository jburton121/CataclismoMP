using DigitalSun.Castle;
using DigitalSun.Castle.Macro;
using DigitalSun.Castle.UI;

namespace CataclismoMP;

internal static partial class SkirmishSync
{
    private readonly record struct SavedSkirmish(string Key, DifficultyType Difficulty, ulong Guest);
    private static SavedSkirmish? pendingSavedSkirmish;

    private static bool StartSavedSkirmish(MainMenuUIController __instance, SkirmishScenario __0, DifficultyType __1)
    {
        pendingSavedSkirmish = null;
        if (connection is not { HasCompatiblePeer: true })
            return true;
        if (!connection.IsHost)
        {
            connection.SetStatus("The host chooses the Skirmish save.");
            return false;
        }

        var key = __0?.scenarioNameKey;
        if (__instance.CurrentState == MainMenuUIController.States.SelectSkirmishToPlaySection
            && IsMapKey(key) && Enum.IsDefined(typeof(DifficultyType), __1))
        {
            pendingSavedSkirmish = new SavedSkirmish(key, __1, connection.PeerId);
            connection.SetStatus("Loading the host’s Skirmish save.");
        }
        return true;
    }

    private static bool TryPrepareRestoredHost(LevelManager current)
    {
        if (pendingSavedSkirmish is not { } selected)
            return false;
        pendingSavedSkirmish = null;
        if (connection is not { IsHost: true })
            return false;
        var data = current._scenarioLoadingData?.TryCast<SkirmishScenarioLoadingData>();
        var slot = current.GetLoadedSaveSlot();
        if (current._isFreshNewScenario || data == null || data.scenarioKeyName != selected.Key
            || slot == null || slot.scenarioType != ScenarioType.Skirmish)
        {
            connection.SetStatus("The selected Skirmish save did not load. No co-op match was started.");
            return false;
        }

        match = Guid.NewGuid().ToString("N");
        MapKey = selected.Key;
        boundGuest = selected.Guest;
        hostDifficulty = (int)selected.Difficulty;
        return true;
    }

    private static void StartRestoredHost()
    {
        EnableBackgroundHost();
        SkirmishOrders.Begin(match, connection, isGuest: false, awaitSnapshot: true);
        var guestConnected = connection.HasCompatiblePeer && connection.PeerId == boundGuest;
        reconnectStage = guestConnected ? ReconnectStage.Loading : ReconnectStage.Waiting;
        StartReconnectDeadline(loading: true);
        nextReconnectAnnouncement = 0;
        connection.ListLiveSkirmish(true);
        connection.SetStatus(guestConnected
            ? "Host save restored. Joining the guest."
            : "Host save restored. Invite the original guest to join.");
        log.LogInfo($"Co-op host restored Skirmish {MapKey} at tick {level._timeManager.GetScaledGameTimeTicks()}.");
    }
}
