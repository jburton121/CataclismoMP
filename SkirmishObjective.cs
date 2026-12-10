using System.Text.Json;
using BepInEx.Logging;
using DigitalSun.Castle;
using DigitalSun.Castle.EnemyManagement;
using DigitalSun.Castle.UI;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
using QuestList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.QuestController>;

namespace CataclismoMP;

internal static class SkirmishObjective
{
    private const int ChunkSize = 400;
    private const int MaxSnapshotBytes = 32768;
    private const int MaxChunks = (4 * ((MaxSnapshotBytes + 2) / 3) + ChunkSize - 1) / ChunkSize;

    private readonly record struct Identity(bool Optional, string Key, int Type, int Occurrence);
    private readonly record struct Row(Identity Id, string Guid, string SummaryKey, QuestState State, bool Visible, string Progress);
    private readonly record struct Entry(QuestController Quest, Identity Id, string Guid, string SummaryKey);
    private readonly record struct Projection(QuestController Quest, Row Row);

    private static ManualLogSource log;
    private static QuestsManager manager;
    private static Row[] published, incoming;
    private static string[] chunks;
    private static int sentRevision, receivedRevision, chunkRevision, chunkCount, hudDepth;
    private static double nextSample, nextRefresh;
    private static bool guestViewReady, panelDirty, warned;
    internal static int SentRevision => sentRevision;
    internal static int AppliedRevision { get; private set; }
    private static readonly Dictionary<IntPtr, string> hostWaveLabels = new();
    private static readonly Dictionary<IntPtr, Projection> guestView = new();
    private static readonly Dictionary<(Identity Id, string Guid), QuestController> displayQuests = new();
    private static readonly List<QuestController> retired = new();

    internal static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        Patch(typeof(QuestSlot), nameof(QuestSlot.Refresh), nameof(BeginHudRead), nameof(ShowProgress), nameof(EndHudRead));
        Patch(typeof(QuestsPanelController), nameof(QuestsPanelController.RefreshHighlightedQuestSlot),
            nameof(BeginHudRead), finallyWith: nameof(EndHudRead));
        Patch(typeof(QuestsPanelController), nameof(QuestsPanelController.UpdateQuestInfo),
            nameof(BeginHudRead), finallyWith: nameof(EndHudRead), args: [typeof(QuestController)]);
        Patch(typeof(QuestController), nameof(QuestController.IsFulfilled), nameof(ReadFulfilled));
        Patch(typeof(QuestController), nameof(QuestController.IsFailed), nameof(ReadFailed));
        Patch(typeof(QuestController), nameof(QuestController.IsPending), nameof(ReadPending));
        Patch(typeof(QuestController), nameof(QuestController.CanBeVisible), nameof(ReadVisibility));
        Patch(typeof(QuestsManager), nameof(QuestsManager.GetMainQuestControllers), after: nameof(AddMainRows));
        Patch(typeof(QuestsManager), nameof(QuestsManager.GetOptionalQuestControllers), after: nameof(AddOptionalRows));

        void Patch(Type owner, string name, string before = null, string after = null, string finallyWith = null, Type[] args = null)
        {
            var method = AccessTools.DeclaredMethod(owner, name, args ?? Type.EmptyTypes);
            if (method == null || method.IsStatic)
                throw new MissingMethodException(owner.FullName, name);
            harmony.Patch(method, before == null ? null : new HarmonyMethod(typeof(SkirmishObjective), before),
                after == null ? null : new HarmonyMethod(typeof(SkirmishObjective), after),
                finalizer: finallyWith == null ? null : new HarmonyMethod(typeof(SkirmishObjective), finallyWith));
        }
    }

    internal static void Publish(SteamLobby connection, string match, bool force = false)
    {
        var now = Time.realtimeSinceStartupAsDouble;
        if (connection is not { HasCompatiblePeer: true } || (!force && now < nextSample))
            return;
        nextSample = now + 0.25d;
        try
        {
            if (!FindManager())
                return;
            var catalog = Catalog(includeHidden: false);
            var rows = new Row[catalog.Count];
            var labels = new Dictionary<IntPtr, string>();
            for (var i = 0; i < rows.Length; i++)
            {
                var entry = catalog[i];
                var quest = entry.Quest;
                var state = quest.GetQuestState();
                var visible = quest.CanBeVisible();
                var progress = visible ? quest.GetProgressInfoText() ?? "" : "";
                if (visible && WaveProgress(quest, state, progress) is { } wave)
                {
                    progress = wave;
                    labels.Add(quest.Pointer, wave);
                }
                rows[i] = new Row(entry.Id, entry.Guid, entry.SummaryKey, state, visible, progress);
            }
            if (published != null && rows.SequenceEqual(published))
                return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(rows);
            if (bytes.Length > MaxSnapshotBytes)
                throw new InvalidOperationException("The objective snapshot exceeds the packet budget.");
            var encoded = Convert.ToBase64String(bytes);
            var count = (encoded.Length + ChunkSize - 1) / ChunkSize;
            var revision = ++sentRevision;
            for (var index = 0; index < count; index++)
            {
                var start = index * ChunkSize;
                var payload = encoded.Substring(start, Math.Min(ChunkSize, encoded.Length - start));
                if (!connection.Send(FormattableString.Invariant($"match objectives {match} {revision} {index} {count} {payload}")))
                    return;
            }
            LogChanges(published, rows, revision, false);
            var changedLabels = labels.Where(item => !hostWaveLabels.TryGetValue(item.Key, out var previous) || previous != item.Value)
                .Select(item => item.Key).ToHashSet();
            published = rows;
            hostWaveLabels.Clear();
            foreach (var pair in labels)
                hostWaveLabels.Add(pair.Key, pair.Value);
            if (changedLabels.Count > 0)
                foreach (var panel in Panels())
                    foreach (var entry in catalog)
                        if (changedLabels.Contains(entry.Quest.Pointer))
                            panel.UpdateQuestInfo(entry.Quest);
        }
        catch (Exception error)
        {
            Warn(error);
        }
    }

    private static bool FindManager()
    {
        if (manager == null)
            manager = Object.FindFirstObjectByType<QuestsManager>();
        return manager != null && manager.IsInitialized();
    }

    private static List<Entry> Catalog(bool includeHidden)
    {
        var seen = new HashSet<IntPtr>();
        var occurrences = new Dictionary<(bool Optional, string Key, int Type), int>();
        var entries = new List<Entry>();
        foreach (var (optional, list) in new[] { (false, manager.GetMainQuestControllers()),
            (true, manager.GetOptionalQuestControllers()), (false, includeHidden ? manager._hiddenMainQuestControllers : null) })
        {
            if (list == null)
                continue;
            foreach (var quest in list)
            {
                var data = quest?.GetQuestData();
                if (data == null || !seen.Add(quest.Pointer))
                    continue;
                var key = data.questKey ?? "";
                var type = (int)quest.GetQuestType();
                var group = (optional, key, type);
                occurrences.TryGetValue(group, out var index);
                occurrences[group] = index + 1;
                var guid = Guid.TryParse(data.uniqueIdentifier.ToString(), out var id) && id != Guid.Empty ? id.ToString("N") : "";
                entries.Add(new Entry(quest, new Identity(optional, key, type, index), guid, data.summarizedQuestKey ?? ""));
            }
        }
        return entries;
    }

    private static string WaveProgress(QuestController quest, QuestState state, string progress)
    {
        var waves = quest.TryCast<DefendEntitiesFromAllWavesQuestController>()?._enemyMasterMind?.TryCast<RegularEnemyMasterMind>();
        if (waves == null || !waves.IsInitialized || waves._completedWaves is not { } cleared)
            return null;
        var total = waves.GetTotalWavesAmount();
        if (total <= 0)
            return null;
        var complete = 0;
        for (var index = 0; index < Math.Min(total, cleared.Length); index++)
            if (cleared[index])
                complete++;
        return $"{progress} ({(state == QuestState.Fulfilled ? total : complete)}/{total})";
    }

    internal static void Receive(string[] parts)
    {
        if (parts.Length != 7 || !SkirmishOrders.Integer(parts[3], out var revision) || revision <= receivedRevision
            || revision < chunkRevision || !SkirmishOrders.Integer(parts[4], out var index)
            || !SkirmishOrders.Integer(parts[5], out var length) || length is < 1 or > MaxChunks
            || index < 0 || index >= length || parts[6].Length is < 1 or > ChunkSize
            || index < length - 1 && parts[6].Length != ChunkSize)
            return;
        if (revision > chunkRevision)
        {
            chunkRevision = revision;
            chunks = new string[length];
            chunkCount = 0;
        }
        if (chunks == null || length != chunks.Length || chunks[index] != null)
            return;
        chunks[index] = parts[6];
        if (++chunkCount != length)
            return;
        try
        {
            var bytes = Convert.FromBase64String(string.Concat(chunks));
            var rows = bytes.Length <= MaxSnapshotBytes ? JsonSerializer.Deserialize<Row[]>(bytes) : null;
            if (rows == null || rows.Any(row => row.Id.Key == null || row.Guid == null
                || row.SummaryKey == null || row.Progress == null || row.Id.Occurrence < 0
                || row.State is < QuestState.Pending or > QuestState.Fulfilled)
                || rows.Select(row => row.Id).Distinct().Count() != rows.Length)
                return;
            receivedRevision = revision;
            incoming = rows;
            nextRefresh = 0d;
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            Warn(error);
        }
        finally
        {
            chunks = null;
        }
    }

    internal static void RefreshGuest()
    {
        var now = Time.realtimeSinceStartupAsDouble;
        if ((incoming == null && !panelDirty) || now < nextRefresh)
            return;
        nextRefresh = now + 0.25d;
        try
        {
            if (!FindManager())
                return;
            if (incoming != null)
            {
                Project(incoming);
                incoming = null;
                AppliedRevision = receivedRevision;
                panelDirty = true;
            }
            var refreshed = false;
            foreach (var panel in Panels())
            {
                foreach (var removed in retired)
                    if (panel.TryGetQuestSlot(removed, out _))
                        panel.HandleQuestDestruction(removed);
                foreach (var projection in guestView.Values)
                {
                    if (!projection.Row.Visible || panel.TryGetQuestSlot(projection.Quest, out _))
                        continue;
                    if (projection.Row.Id.Optional)
                        panel.AddSecondaryQuestSlot(projection.Quest, false);
                    else
                        panel.AddMainQuestSlot(projection.Quest);
                }
                panel.RefreshAllQuestsInfo();
                panel.RefreshHighlightedQuestSlot();
                refreshed = true;
            }
            if (refreshed)
            {
                panelDirty = false;
                retired.Clear();
            }
        }
        catch (Exception error)
        {
            incoming = null;
            panelDirty = false;
            Warn(error);
        }
    }

    private static void Project(Row[] rows)
    {
        var catalog = Catalog(includeHidden: true);
        var oldRows = guestView.Values.Select(projection => projection.Row).ToArray();
        var picked = new HashSet<IntPtr>();
        var usedDisplays = new HashSet<(Identity, string)>();
        guestView.Clear();
        foreach (var row in rows)
        {
            var entry = row.Guid.Length == 0 ? default : catalog.FirstOrDefault(item => item.Guid == row.Guid
                && item.Id.Optional == row.Id.Optional && item.Id.Type == row.Id.Type && !picked.Contains(item.Quest.Pointer));
            if (entry.Quest == null)
                entry = catalog.FirstOrDefault(item => item.Id == row.Id && !picked.Contains(item.Quest.Pointer));
            var quest = entry.Quest;
            if (quest == null)
            {
                var key = (row.Id, row.Guid);
                if (!displayQuests.TryGetValue(key, out quest))
                {
                    if (!row.Visible)
                        continue;
                    // Stock UI uses this shell; it is never initialized or registered with the quest manager.
                    var data = new QuestData { questKey = row.Id.Key, summarizedQuestKey = row.SummaryKey };
                    quest = new QuestController { _questData = data };
                    displayQuests.Add(key, quest);
                }
                usedDisplays.Add(key);
            }
            picked.Add(quest.Pointer);
            guestView.Add(quest.Pointer, new Projection(quest, row));
        }
        foreach (var key in displayQuests.Keys.Where(key => !usedDisplays.Contains(key)).ToArray())
        {
            retired.Add(displayQuests[key]);
            displayQuests.Remove(key);
        }
        guestViewReady = true;
        LogChanges(oldRows, rows, receivedRevision, true);
    }

    private static IEnumerable<QuestsPanelController> Panels() =>
        Object.FindObjectsByType<QuestsPanelController>(FindObjectsSortMode.None).Where(panel =>
            panel != null && panel._questsManager == manager && panel._currentMainQuests != null && panel._currentSecondaryQuests != null);

    private static void LogChanges(Row[] previous, Row[] rows, int revision, bool guest)
    {
        if (!GameHooks.TraceGameplay)
            return;
        foreach (var row in rows)
            if (previous == null || !previous.Contains(row))
                log.LogInfo($"Co-op {(guest ? "guest" : "host")} objective rev={revision} key={row.Id.Key} occurrence={row.Id.Occurrence} optional={row.Id.Optional} state={row.State} visible={row.Visible} progress={JsonSerializer.Serialize(row.Progress)}");
    }

    private static void BeginHudRead(out bool __state)
    {
        __state = SkirmishSync.IsGuestPlaying && guestViewReady;
        if (__state)
            hudDepth++;
    }

    private static void EndHudRead(bool __state)
    {
        if (__state && hudDepth > 0)
            hudDepth--;
    }

    private static void ShowProgress(QuestSlot __instance)
    {
        var quest = __instance.QuestController;
        if (quest == null || __instance._questLabel == null)
            return;
        if (hudDepth > 0 && guestView.TryGetValue(quest.Pointer, out var projection))
            __instance._questLabel.text = projection.Row.Progress;
        else if (hostWaveLabels.TryGetValue(quest.Pointer, out var progress))
            __instance._questLabel.text = progress;
    }

    private static bool ReadFulfilled(QuestController __instance, ref bool __result) => ReadState(__instance, QuestState.Fulfilled, ref __result);
    private static bool ReadFailed(QuestController __instance, ref bool __result) => ReadState(__instance, QuestState.Failed, ref __result);
    private static bool ReadPending(QuestController __instance, ref bool __result) => ReadState(__instance, QuestState.Pending, ref __result);

    private static bool ReadState(QuestController quest, QuestState expected, ref bool result)
    {
        if (hudDepth == 0 || !guestView.TryGetValue(quest.Pointer, out var projection))
            return true;
        result = projection.Row.State == expected;
        return false;
    }

    private static bool ReadVisibility(QuestController __instance, ref bool __result)
    {
        if (hudDepth == 0)
            return true;
        __result = guestView.TryGetValue(__instance.Pointer, out var projection) && projection.Row.Visible;
        return false;
    }

    private static void AddMainRows(QuestsManager __instance, QuestList __result) => AddVisibleRows(__instance, __result, false);
    private static void AddOptionalRows(QuestsManager __instance, QuestList __result) => AddVisibleRows(__instance, __result, true);

    private static void AddVisibleRows(QuestsManager quests, QuestList result, bool optional)
    {
        // Both getters return a stock copy, and this path only runs for the panel's own reads.
        if (hudDepth == 0 || quests != manager || result == null)
            return;
        foreach (var projection in guestView.Values)
            if (projection.Row.Id.Optional == optional && projection.Row.Visible && !result.Contains(projection.Quest))
                result.Add(projection.Quest);
    }

    private static void Warn(Exception error)
    {
        if (warned)
            return;
        warned = true;
        log.LogWarning($"Co-op objectives: {error.Message}");
    }

    internal static void Clear()
    {
        manager = null;
        published = incoming = null;
        chunks = null;
        sentRevision = receivedRevision = chunkRevision = chunkCount = hudDepth = 0;
        AppliedRevision = 0;
        nextSample = nextRefresh = 0d;
        guestViewReady = panelDirty = warned = false;
        hostWaveLabels.Clear();
        guestView.Clear();
        displayQuests.Clear();
        retired.Clear();
    }
}
