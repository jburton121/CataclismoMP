using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DigitalSun.Castle;
using DigitalSun.Castle.UI;
using Object = UnityEngine.Object;

namespace CataclismoMP;

internal static partial class SkirmishWorld
{
    private sealed class ProductionCatalog(ProductionRecipe[] recipes, Dictionary<IntPtr, int> slots, string signature)
    {
        internal readonly ProductionRecipe[] Recipes = recipes;
        internal readonly Dictionary<IntPtr, int> Slots = slots;
        internal readonly string Signature = signature;

        internal static ProductionCatalog Read(ProductionComponent producer)
        {
            var types = producer.GetProductableRecipes();
            if (types == null || types.Count == 0)
                return null;
            var recipes = new ProductionRecipe[types.Count];
            var slots = new Dictionary<IntPtr, int>();
            var keys = new StringBuilder();
            for (var i = 0; i < types.Count; ++i)
            {
                var type = types[i];
                var key = type == null ? "" : type.name ?? "";
                keys.Append(CultureInfo.InvariantCulture, $"{key.Length}:{key}");
                if (type == null || producer.GetProductionRecipe(type) is not { } recipe || recipe == null)
                    continue;
                recipes[i] = recipe;
                slots.TryAdd(recipe.Pointer, i);
            }
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(keys.ToString()));
            return new ProductionCatalog(recipes, slots, Convert.ToHexString(digest.AsSpan(0, 8)));
        }
    }

    private static void SendProductionQueue(int id, HostEntity item)
    {
        if (item.Producer == null || item.Producer.GetProductionQueue() is not { } queue || queue == null)
            return;
        if (GameHooks.TraceGameplay && item.ProductionRecipes == null)
            AuditProducerUpgrades(item);
        if (queue.Count == 0 && item.PublishedProduction == null)
            return;
        item.ProductionRecipes ??= ProductionCatalog.Read(item.Producer);
        if (item.ProductionRecipes is not { } catalog)
            return;

        var ticks = queue.Count == 0 ? 0 : Math.Max(0, item.Producer._productionProgressTime.Ticks);
        var message = new StringBuilder(FormattableString.Invariant($"match production {match} {id} {catalog.Signature} {ticks}"));
        foreach (var recipe in queue)
        {
            if (recipe == null || !catalog.Slots.TryGetValue(recipe.Pointer, out var slot))
                return;
            message.Append(CultureInfo.InvariantCulture, $" {slot}");
        }
        // shortcut: one packet covers stock queues, split the payload if larger queues are supported.
        if (message.Length > BatchLimit)
        {
            if (!item.ProductionPacketTooLarge)
                log.LogWarning($"Co-op host production queue for id={id} exceeds the packet limit.");
            item.ProductionPacketTooLarge = true;
            return;
        }
        item.ProductionPacketTooLarge = false;
        var snapshot = message.ToString();
        if (snapshot == item.PublishedProduction || !connection.Send(snapshot))
            return;
        item.PublishedProduction = snapshot;
        if (GameHooks.TraceGameplay)
            log.LogInfo($"Co-op host production id={id} queued={queue.Count} elapsed={ticks}.");
    }

    private static void ReceiveProductionQueue(string[] parts)
    {
        if (parts.Length < 6 || !SkirmishOrders.Integer(parts[3], out var id)
            || !replicas.TryGetValue(id, out var replica) || replica.Producer == null
            || !SkirmishOrders.Counter(parts[5], out var ticks))
        {
            SkirmishSync.FailSnapshotRow("invalid or missing production queue");
            return;
        }
        var producer = replica.Producer;
        if (replica.ProductionRecipes?.Signature != parts[4])
            replica.ProductionRecipes = ProductionCatalog.Read(producer);
        if (replica.ProductionRecipes is not { } catalog || catalog.Signature != parts[4])
        {
            if (!replica.ProductionCatalogMismatch)
                log.LogWarning($"Co-op guest production queue for host id={id} has a different recipe catalog.");
            replica.ProductionCatalogMismatch = true;
            SkirmishSync.FailSnapshotRow($"production catalog differs for {id}");
            return;
        }
        if (producer.GetProductionQueue() is not { } queue || queue == null)
        {
            SkirmishSync.FailSnapshotRow($"production queue is unavailable for {id}");
            return;
        }

        var count = parts.Length - 6;
        var recipes = new ProductionRecipe[count];
        var previousCount = queue.Count;
        var changed = previousCount != count;
        for (var i = 0; i < count; ++i)
        {
            if (!SkirmishOrders.Integer(parts[6 + i], out var index) || index < 0 || index >= catalog.Recipes.Length
                || catalog.Recipes[index] == null)
            {
                SkirmishSync.FailSnapshotRow($"production recipe did not resolve for {id}");
                return;
            }
            recipes[i] = catalog.Recipes[index];
            if (!changed && (queue[i] == null || queue[i].Pointer != recipes[i].Pointer))
                changed = true;
        }
        producer._productionProgressTime = Il2CppSystem.TimeSpan.FromTicks(count == 0 ? 0 : ticks);
        if (changed)
        {
            queue.Clear();
            foreach (var recipe in recipes)
                queue.Add(recipe);
            producer.OnProductionQueueModificationEventHandler?.Invoke(replica.Entity, queue);
            // The selected-entity subsection only subscribes once the producer has a queue.
            if (Object.FindFirstObjectByType<SelectedEntityManagementPanelController>() is { } panel && panel != null
                && panel.SelectionManager?.GetSuperselectedEntity()?.TryCast<WorldEntity>() is { } selected
                && selected != null && selected.Pointer == replica.Entity.Pointer)
                panel.RefreshAfterActionPerformed();
        }
        if (GameHooks.TraceGameplay)
            log.LogInfo($"Co-op guest production host id={id} queued={queue.Count} elapsed={ticks} queueChanged={changed}.");
    }

    private static void ClearProductionQueue(Replica replica)
    {
        if (replica.ProductionRecipes == null || replica.Producer == null
            || replica.Producer.GetProductionQueue() is not { } queue || queue == null)
            return;
        queue.Clear();
        replica.Producer._productionProgressTime = Il2CppSystem.TimeSpan.FromTicks(0);
    }
}
