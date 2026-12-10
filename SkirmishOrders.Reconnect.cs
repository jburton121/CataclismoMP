namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    internal static bool HostMatchEnded { get; private set; }
    internal static bool HasHostSession => match != null && !guest;

    internal static void SuspendGuestOrders()
    {
        controlsReady = false;
        pendingBuilds.Clear();
        pendingBlueprintReceipts.Clear();
    }

    internal static void AttachReturningGuest(string id)
    {
        match = id;
        highestRequest = 0;
        receipts.Clear();
        publishedStockpile = null;
        nextStockpile = 0;
        publishedCaps.Clear();
        nextCapRefresh = 0;
        publishedProsperity = null;
        publishedResearching.Clear();
        completedTechnologies.Clear();
        foreach (var name in technologyHistory)
            completedTechnologies.Enqueue(name);
        pendingUnlocks.Clear();
        foreach (var token in grantedUnlocks)
            pendingUnlocks.Enqueue(token);
        publishedRebuildSites.Clear();
        publishedRebuildReady = null;
        SkirmishWorld.AttachReturningGuest(id);
    }

    internal static bool PublishReconnectSnapshot()
    {
        if (!PublishUpgradeState())
            return false;
        PublishCheatUnlocks(int.MaxValue);
        if (pendingUnlocks.Count != 0 || !SkirmishWorld.SendState(forceReliable: true))
            return false;
        SyncRebuildSites();
        SyncStockpile();
        PublishCapacities();
        return true;
    }

    internal static void FinishReturningGuest() => controlsReady = !HostMatchEnded;

    internal static void EnableGuestOrders(string message)
    {
        controlsReady = true;
        connection.SetStatus(message);
    }
}
