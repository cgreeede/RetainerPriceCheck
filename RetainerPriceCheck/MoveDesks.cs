using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>
/// Retainer to bags, using the same action as "Retrieve from Retainer" in the item's menu.
/// The most valuable wanted stack goes first, so limited bag space goes to the best items.
/// </summary>
/// <param name="price">Looks up the current suggestion for an item, or null if there isn't one.</param>
public sealed unsafe class WithdrawDesk(Category wanted, int keepFree, Func<uint, bool, int, Suggestion?> price) : IMoveDesk
{
    public bool HasRoom => Slots.FreeInBags() > keepFree;

    public Stack? Next(IReadOnlySet<Stack> except)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        Stack? best = null;
        long bestValue = -1;
        foreach (var stack in Slots.Read(InventoryScanner.RetainerPages))
        {
            if (except.Contains(stack) || !sheet.TryGetRow(stack.ItemId, out var item))
                continue;

            var sellable = InventoryScanner.IsMarketable(Slots.Get(stack), item);
            var suggestion = sellable ? price(stack.ItemId, stack.Hq, stack.Quantity) : null;
            var category = sellable ? Categories.Of(suggestion) : Category.NotMarketable;
            var value = Math.Max(suggestion?.Price ?? 0, item.PriceLow) * stack.Quantity;
            if (wanted.HasFlag(category) && value > bestValue)
                (best, bestValue) = (stack, value);
        }

        return best;
    }

    public Stack? Look(Stack stack) => Slots.Look(stack.Container, stack.Slot);

    public bool Move(Stack stack) => Slots.Send(stack, 0);
}

/// <summary>
/// Bags or armoury to retainer, using the same action as "Entrust to Retainer". Only touches slots that
/// were empty at the start, so it can't store anything you were already carrying.
/// </summary>
public sealed class StoreDesk(InventoryType[] source, IReadOnlySet<(uint, int)> alreadyUsed) : IMoveDesk
{
    public bool HasRoom => Slots.HasEmpty(InventoryScanner.RetainerPages);

    public Stack? Next(IReadOnlySet<Stack> except)
    {
        foreach (var stack in Slots.Read(source))
        {
            if (!alreadyUsed.Contains((stack.Container, stack.Slot)) && !except.Contains(stack))
                return stack;
        }

        return null;
    }

    public Stack? Look(Stack stack) => Slots.Look(stack.Container, stack.Slot);

    public bool Move(Stack stack) => Slots.Send(stack, 1);
}

/// <summary>
/// Has the open retainer sell approved items to an NPC, using the same action as "Have Retainer Sell
/// Items". If the game asks to confirm a sale, the answer is no and the item is skipped.
/// </summary>
/// <param name="approved">NPC price per unit, by item and quality.</param>
public sealed unsafe class NpcDesk(InventoryType[] source, IReadOnlyDictionary<(uint ItemId, bool Hq), long> approved) : IMoveDesk
{
    public long Gil { get; private set; }
    public bool HasRoom => true;

    public Stack? Next(IReadOnlySet<Stack> except)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        foreach (var stack in Slots.Read(source))
        {
            if (!except.Contains(stack) && approved.ContainsKey((stack.ItemId, stack.Hq))
                && sheet.TryGetRow(stack.ItemId, out var item) && InventoryScanner.IsMarketable(Slots.Get(stack), item))
                return stack;
        }

        return null;
    }

    public Stack? Look(Stack stack) => Slots.Look(stack.Container, stack.Slot);

    public bool Move(Stack stack) => !SalePrompt.IsOpen && Slots.Send(stack, 5);

    public void Done(Stack stack) => Gil += approved[(stack.ItemId, stack.Hq)] * stack.Quantity;

    public void GaveUp(Stack stack) => SalePrompt.Answer(false);
}

/// <summary>Reads item slots and sends retainer item actions. Framework thread only.</summary>
public static unsafe class Slots
{
    public static int FreeInBags()
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : (int)manager->GetEmptySlotsInBag();
    }

    public static bool HasEmpty(InventoryType[] types)
    {
        foreach (var type in types)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            for (var i = 0; i < container->GetSize(); i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && slot->IsEmpty())
                    return true;
            }
        }

        return false;
    }

    public static List<Stack> Read(InventoryType[] types)
    {
        var result = new List<Stack>();
        foreach (var type in types)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            for (var i = 0; i < container->GetSize(); i++)
            {
                if (Look((uint)type, i) is { } stack)
                    result.Add(stack);
            }
        }

        return result;
    }

    public static Stack? Look(uint container, int slot)
    {
        var item = InventoryManager.Instance()->GetInventorySlot((InventoryType)container, slot);
        return item == null || item->IsEmpty()
            ? null
            : new Stack(container, slot, item->GetBaseItemId(), item->IsHighQuality(), (int)item->GetQuantity());
    }

    public static InventoryItem* Get(Stack stack)
        => InventoryManager.Instance()->GetInventorySlot((InventoryType)stack.Container, stack.Slot);

    /// <param name="action">0 retrieves from the retainer, 1 entrusts to them, 5 has them sell it to an NPC.</param>
    public static bool Send(Stack stack, ulong action)
    {
        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive())
            return false;

        agent->InventoryContextEvent.HandleCallback((uint)stack.Slot, (InventoryType)stack.Container, 0, action);
        return true;
    }
}
