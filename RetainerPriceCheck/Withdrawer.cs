using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>
/// Takes chosen items from the open retainer, one stack at a time, using the same action as
/// "Retrieve from Retainer" in the item's menu. It has no way to sell, list or discard anything.
/// </summary>
/// <param name="price">Looks up the current suggestion for an item, or null if there isn't one.</param>
public sealed unsafe class Withdrawer(Category wanted, int keepFree, Func<uint, bool, int, Suggestion?> price)
{
    private const ulong RetrieveFromRetainer = 0;

    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(3);

    private readonly record struct Slot(InventoryType Type, int Index, uint ItemId, bool Hq, int Quantity);

    private readonly HashSet<Slot> refused = [];
    private Slot? pending;
    private DateTime waitUntil;
    private DateTime pendingSince;
    private DateTime? finishedAt;
    private int refusedInARow;

    public int Moved { get; private set; }
    public int Refused { get; private set; }
    public bool BagsFull { get; private set; }

    /// <summary>Several stacks in a row wouldn't move, so something is wrong.</summary>
    public bool Broken => refusedInARow >= 5;

    public static int FreeSlots()
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : (int)manager->GetEmptySlotsInBag();
    }

    /// <summary>Call when a new retainer is about to be opened.</summary>
    public void NextRetainer()
    {
        refused.Clear();
        pending = null;
        finishedAt = null;
        waitUntil = DateTime.MinValue;
    }

    /// <summary>Call every frame while the retainer's inventory is open. Returns true when done with them.</summary>
    public bool Tick(DateTime now)
    {
        // Give the contents a moment to arrive before touching anything.
        if (waitUntil == DateTime.MinValue)
        {
            waitUntil = now + Settle;
            return false;
        }

        if (pending is { } moving)
        {
            if (Look(moving.Type, moving.Index) != moving)
            {
                Moved++;
                refusedInARow = 0;
                pending = null;
                waitUntil = now + Between;
            }
            else if (now - pendingSince > GiveUp)
            {
                // Usually a unique item you already carry.
                Plugin.Log.Warning("Could not withdraw {Slot}", moving);
                refused.Add(moving);
                Refused++;
                refusedInARow++;
                pending = null;
            }

            return false;
        }

        if (now < waitUntil)
            return false;

        // The window stays open briefly so the scanner records what is left.
        if (finishedAt is { } finished)
            return now - finished > Settle + Settle;

        BagsFull = FreeSlots() <= keepFree;
        if (Broken || BagsFull || Best() is not { } next)
        {
            finishedAt = now;
            return false;
        }

        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive())
            return false;

        agent->InventoryContextEvent.HandleCallback((uint)next.Index, next.Type, 0, RetrieveFromRetainer);
        pending = next;
        pendingSince = now;
        return false;
    }

    /// <summary>The most valuable wanted stack, so limited bag space goes to the best items first.</summary>
    private Slot? Best()
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        var found = new List<(Slot Slot, long Value)>();
        foreach (var type in InventoryScanner.RetainerPages)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return null;

            for (var i = 0; i < container->GetSize(); i++)
            {
                if (Look(type, i) is not { } slot || refused.Contains(slot) || !sheet.TryGetRow(slot.ItemId, out var item))
                    continue;

                var sellable = InventoryScanner.IsMarketable(container->GetInventorySlot(i), item);
                var suggestion = sellable ? price(slot.ItemId, slot.Hq, slot.Quantity) : null;
                var category = sellable ? Categories.Of(suggestion) : Category.NotMarketable;
                if (wanted.HasFlag(category))
                    found.Add((slot, Math.Max(suggestion?.Price ?? 0, item.PriceLow) * slot.Quantity));
            }
        }

        return found.Count == 0 ? null : found.MaxBy(f => f.Value).Slot;
    }

    private static Slot? Look(InventoryType type, int index)
    {
        var item = InventoryManager.Instance()->GetInventorySlot(type, index);
        return item == null || item->IsEmpty()
            ? null
            : new Slot(type, index, item->GetBaseItemId(), item->IsHighQuality(), (int)item->GetQuantity());
    }
}
