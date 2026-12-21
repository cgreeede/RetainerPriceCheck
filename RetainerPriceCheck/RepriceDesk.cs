using System;
using System.Collections.Generic;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>Drives "Adjust Price" and "Return to Retainer" in the game's own sell list.</summary>
public sealed unsafe class RepriceDesk : IRepriceDesk
{
    private const uint AdjustPriceText = 959;
    private const uint ReturnText = 958;
    private const int FirstMenuEntry = 8;

    private readonly string adjustPrice = Plugin.DataManager.GetExcelSheet<Addon>().GetRow(AdjustPriceText).Text.ExtractText().Trim();
    private readonly string returnToRetainer = Plugin.DataManager.GetExcelSheet<Addon>().GetRow(ReturnText).Text.ExtractText().Trim();

    public bool MenuOpen => InventoryScanner.IsOpen("ContextMenu");
    public bool DialogOpen => SellDesk.Dialog() != null;

    public long DialogPrice
    {
        get
        {
            var dialog = SellDesk.Dialog();
            return dialog == null || dialog->AskingPrice == null ? 0 : dialog->AskingPrice->Value;
        }
    }

    public IEnumerable<MarketEntry> Entries()
    {
        var result = new List<MarketEntry>();
        var agent = AgentRetainer.Instance();
        var market = SellDesk.Market();
        if (agent == null || market == null)
            return result;

        var rows = agent->SellListEntries;
        for (var row = 0; row < Math.Min(agent->SellListEntryCount, rows.Length); row++)
        {
            var index = rows[row].InventorySlot;
            var slot = market->GetInventorySlot(index);
            if (slot == null || slot->IsEmpty())
                continue;

            result.Add(new MarketEntry(row, index, slot->GetBaseItemId(), slot->IsHighQuality(), (int)slot->GetQuantity(),
                (long)InventoryManager.Instance()->GetRetainerMarketPrice((short)index)));
        }

        return result;
    }

    public void OpenMenu(MarketEntry entry) => Fire("RetainerSellList", 0, entry.Row, 1);

    public bool ChooseAdjustPrice() => Choose(adjustPrice);

    public bool ChooseReturn() => Choose(returnToRetainer);

    private bool Choose(string text)
    {
        var menu = Window("ContextMenu");
        if (menu == null || text.Length == 0 || menu->AtkValuesCount <= FirstMenuEntry)
            return false;

        var count = Math.Min((int)menu->AtkValues[0].UInt, menu->AtkValuesCount - FirstMenuEntry);
        for (var i = 0; i < count; i++)
        {
            var value = menu->AtkValues[FirstMenuEntry + i];
            if (value.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString)
                || value.String.Value == null)
                continue;

            if (MemoryHelper.ReadSeStringNullTerminated((nint)value.String.Value).TextValue.Trim() != text)
                continue;

            Fire("ContextMenu", 0, i, 0, 0, 0);
            return true;
        }

        return false;
    }

    public void CloseMenu()
    {
        var menu = Window("ContextMenu");
        if (menu != null)
            menu->Close(true);
    }

    public void Fill(long price)
    {
        var dialog = SellDesk.Dialog();
        if (dialog != null && dialog->AskingPrice != null)
            dialog->AskingPrice->SetValue((int)price);
    }

    public void Confirm() => SellDesk.ConfirmDialog();

    public void CloseDialog()
    {
        var dialog = Window("RetainerSell");
        if (dialog != null)
            dialog->Close(true);
    }

    private static AtkUnitBase* Window(string name)
        => InventoryScanner.IsOpen(name) ? (AtkUnitBase*)Plugin.GameGui.GetAddonByName(name).Address : null;

    private static void Fire(string window, params ReadOnlySpan<int> numbers)
    {
        var addon = Window(window);
        if (addon == null)
            return;

        var values = stackalloc AtkValue[numbers.Length];
        for (var i = 0; i < numbers.Length; i++)
            values[i] = new AtkValue { Type = AtkValueType.Int, Int = numbers[i] };
        addon->FireCallback((uint)numbers.Length, values, true);
    }
}
