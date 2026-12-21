using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>Drives the game's own "Put Up for Sale" window.</summary>
/// <param name="allow">Limits which stacks may be listed, or null for all.</param>
public sealed unsafe class SellDesk(InventoryType[] source, System.Func<Stack, bool>? allow = null) : ISellDesk
{
    private const ulong PutUpForSale = 2;
    private const int MaxListings = 20;

    public int FreeListings
    {
        get
        {
            var market = Market();
            if (market == null)
                return 0;

            var used = 0;
            for (var i = 0; i < market->GetSize(); i++)
            {
                var slot = market->GetInventorySlot(i);
                if (slot != null && !slot->IsEmpty())
                    used++;
            }

            return MaxListings - used;
        }
    }

    public bool DialogOpen => Dialog() != null;

    public (long Price, int Quantity) DialogValues
    {
        get
        {
            var dialog = Dialog();
            return dialog == null || dialog->AskingPrice == null || dialog->Quantity == null
                ? (0, 0)
                : (dialog->AskingPrice->Value, dialog->Quantity->Value);
        }
    }

    public IEnumerable<Stack> Stacks()
    {
        var result = new List<Stack>();
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        foreach (var type in source)
        {
            var container = InventoryManager.Instance()->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            for (var i = 0; i < container->GetSize(); i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->IsEmpty() || !sheet.TryGetRow(slot->GetBaseItemId(), out var item)
                    || !InventoryScanner.IsMarketable(slot, item))
                    continue;

                var stack = new Stack((uint)type, i, item.RowId, slot->IsHighQuality(), (int)slot->GetQuantity());
                if (allow is null || allow(stack))
                    result.Add(stack);
            }
        }

        return result;
    }

    public bool DialogIsFor(Stack stack)
    {
        var agent = AgentRetainer.Instance();
        if (agent == null || agent->SellItemInventoryType != (InventoryType)stack.Container
            || agent->SellItemInventorySlot != stack.Slot)
            return false;

        var slot = InventoryManager.Instance()->GetInventorySlot((InventoryType)stack.Container, stack.Slot);
        return slot != null && slot->GetBaseItemId() == stack.ItemId && slot->IsHighQuality() == stack.Hq;
    }

    public void OpenDialog(Stack stack)
    {
        var agent = AgentRetainer.Instance();
        if (agent != null && agent->IsAgentActive())
            agent->InventoryContextEvent.HandleCallback((uint)stack.Slot, (InventoryType)stack.Container, 0, PutUpForSale);
    }

    public void Fill(long price, int quantity)
    {
        var dialog = Dialog();
        if (dialog == null || dialog->AskingPrice == null || dialog->Quantity == null)
            return;

        dialog->Quantity->SetValue(quantity);
        dialog->AskingPrice->SetValue((int)price);
    }

    public void Confirm() => ConfirmDialog();

    public static void ConfirmDialog()
    {
        var dialog = Dialog();
        if (dialog == null || dialog->Confirm == null || !dialog->Confirm->IsEnabled)
            return;

        var confirm = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        ((AtkUnitBase*)dialog)->FireCallback(1, &confirm, true);
    }

    public void CloseDialog()
    {
        var dialog = Dialog();
        if (dialog != null)
            ((AtkUnitBase*)dialog)->Close(true);
    }

    public int CountListed(uint itemId, bool hq, int quantity, long price)
    {
        var market = Market();
        if (market == null)
            return 0;

        var count = 0;
        for (var i = 0; i < market->GetSize(); i++)
        {
            var slot = market->GetInventorySlot(i);
            if (slot != null && !slot->IsEmpty() && slot->GetBaseItemId() == itemId && slot->IsHighQuality() == hq
                && slot->GetQuantity() == quantity && (long)InventoryManager.Instance()->GetRetainerMarketPrice((short)i) == price)
                count++;
        }

        return count;
    }

    public static InventoryContainer* Market()
    {
        var market = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
        return market != null && market->IsLoaded ? market : null;
    }

    public static AddonRetainerSell* Dialog()
        => InventoryScanner.IsOpen("RetainerSell") ? (AddonRetainerSell*)Plugin.GameGui.GetAddonByName("RetainerSell").Address : null;
}
