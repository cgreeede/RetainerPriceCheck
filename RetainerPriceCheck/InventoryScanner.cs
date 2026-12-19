using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>Reads item containers from game memory. Call only from the framework thread.</summary>
public sealed unsafe class InventoryScanner(Configuration config)
{
    public static readonly InventoryType[] Bags =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    public static readonly InventoryType[] RetainerPages =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
        InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7,
    ];

    private ulong lastSeenRetainer;

    public List<StoredItem> BagItems { get; private set; } = [];

    /// <summary>Retainers the game knows about that haven't been scanned. Filled after visiting a bell.</summary>
    public List<string> Unscanned { get; private set; } = [];

    /// <summary>Set once an open sell list has been fully read. Whoever waits for it resets it first.</summary>
    public bool SellListScanned { get; set; }

    public Dictionary<ulong, RetainerSnapshot> Snapshots(ulong character)
    {
        if (!config.Retainers.TryGetValue(character, out var result))
            config.Retainers[character] = result = [];
        return result;
    }

    public void ScanBags()
    {
        if (Read(Bags, false) is not { } items)
            return;

        items.AddRange(Read([InventoryType.Crystals], false) ?? []);
        if (config.IncludeArmoury && Read(Armoury, false) is { } armoury)
            items.AddRange(armoury);

        BagItems = Merge(items);
    }

    /// <summary>Saves the open retainer's contents. Returns true if something changed.</summary>
    public bool ScanRetainer(ulong character)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return false;

        var changed = UpdateRetainerList(manager, character);

        // Only trust the containers while a window showing them is open. Between retainers they can
        // still hold the previous one's items.
        var sellListOpen = IsOpen("RetainerSellList");
        if (!sellListOpen && !IsOpen("InventoryRetainer") && !IsOpen("InventoryRetainerLarge"))
        {
            lastSeenRetainer = 0;
            return changed;
        }

        var active = manager->GetActiveRetainer();
        if (active == null || active->RetainerId == 0)
            return changed;

        // Wait for a second look at the same retainer so the data has settled.
        if (lastSeenRetainer != active->RetainerId)
        {
            lastSeenRetainer = active->RetainerId;
            return changed;
        }

        if (Read(RetainerPages, false) is not { } raw)
            return changed;

        raw.AddRange(Read([InventoryType.RetainerCrystals], false) ?? []);

        var snapshots = Snapshots(character);
        var isNew = !snapshots.TryGetValue(active->RetainerId, out var snapshot);
        snapshot ??= new RetainerSnapshot();

        var items = Merge(raw);
        var listed = snapshot.Listed;

        // A price of 0 means prices haven't arrived yet.
        if (sellListOpen && Read([InventoryType.RetainerMarket], true) is { } current && current.All(i => i.Price > 0))
        {
            listed = current;
            SellListScanned = true;
        }

        var used = Slots.Read(RetainerPages).Count;
        var wearing = Slots.Read([InventoryType.RetainerEquippedItems]).Count;
        var same = !isNew && used == snapshot.UsedSlots && wearing == snapshot.Wearing && active->Gil == snapshot.Gil
            && Same(items, snapshot.Items) && Same(listed, snapshot.Listed)
            && DateTime.UtcNow - snapshot.ScannedUtc < TimeSpan.FromMinutes(1);
        if (same)
            return changed;

        // Replaced rather than edited, so a list being read elsewhere never changes underneath it.
        snapshots[active->RetainerId] = new RetainerSnapshot
        {
            Name = active->NameString,
            ScannedUtc = DateTime.UtcNow,
            Items = items,
            Listed = listed,
            UsedSlots = used,
            Wearing = wearing,
            Gil = active->Gil,
        };
        return true;
    }

    private bool UpdateRetainerList(RetainerManager* manager, ulong character)
    {
        var known = new Dictionary<ulong, string>();
        foreach (ref var retainer in manager->Retainers)
        {
            if (retainer.RetainerId != 0)
                known[retainer.RetainerId] = retainer.NameString;
        }

        if (known.Count == 0)
            return false;

        var snapshots = Snapshots(character);
        Unscanned = known.Where(k => !snapshots.ContainsKey(k.Key)).Select(k => k.Value).ToList();

        var dismissed = snapshots.Keys.Where(id => !known.ContainsKey(id)).ToList();
        foreach (var id in dismissed)
            snapshots.Remove(id);
        return dismissed.Count > 0;
    }

    /// <summary>
    /// Items without a search category can't go on the market board. Any spiritbond binds an item to
    /// you; on collectables that same field holds collectability.
    /// </summary>
    public static bool IsMarketable(InventoryItem* slot, Item item)
        => item.ItemSearchCategory.RowId != 0 && !slot->IsCollectable() && slot->GetSpiritbondOrCollectability() == 0;

    public static bool IsOpen(string addon)
    {
        var ptr = Plugin.GameGui.GetAddonByName(addon);
        return !ptr.IsNull && ptr.IsReady && ptr.IsVisible;
    }

    private static bool Same(List<StoredItem>? a, List<StoredItem>? b)
        => a is null || b is null ? ReferenceEquals(a, b) : a.SequenceEqual(b);

    private static List<StoredItem> Merge(IEnumerable<StoredItem> items)
        => items.GroupBy(i => (i.ItemId, i.Hq))
            .Select(g => new StoredItem(g.Key.ItemId, g.Key.Hq, g.Sum(i => i.Quantity)))
            .OrderBy(i => i.ItemId).ThenBy(i => i.Hq).ToList();

    /// <summary>Returns null if any container hasn't loaded yet.</summary>
    private static List<StoredItem>? Read(InventoryType[] types, bool withPrices)
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return null;

        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        var result = new List<StoredItem>();
        foreach (var type in types)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return null;

            for (var i = 0; i < container->GetSize(); i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->IsEmpty())
                    continue;

                var id = slot->GetBaseItemId();
                if (!sheet.TryGetRow(id, out var item) || !IsMarketable(slot, item))
                    continue;

                var price = withPrices ? (long)manager->GetRetainerMarketPrice((short)i) : 0;
                result.Add(new StoredItem(id, slot->IsHighQuality(), (int)slot->GetQuantity(), price));
            }
        }

        return result;
    }
}
