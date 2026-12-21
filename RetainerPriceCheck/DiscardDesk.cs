using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>Drives the game's own discard question.</summary>
public sealed unsafe class DiscardDesk : IDiscardDesk
{
    private const int DiscardDialog = 1;

    public Stack? Look(Stack stack) => Slots.Look(stack.Container, stack.Slot);

    public void Request(Stack stack)
    {
        Plugin.Log.Information("Discard: asking about {Stack}", stack);
        var slot = Slots.Get(stack);
        var agent = AgentInventoryContext.Instance();
        if (slot != null && agent != null)
            agent->DiscardItem(slot, (InventoryType)stack.Container, stack.Slot, 0);
    }

    public bool PromptOpen => SalePrompt.IsOpen;

    public bool PromptIsFor(Stack stack)
    {
        var agent = AgentInventoryContext.Instance();
        if (agent != null)
            Plugin.Log.Information("Discard: question shown for item {Item} x{Quantity}, dialog {Dialog}",
                agent->DiscardDummyItem.GetBaseItemId(), agent->DiscardDummyItem.GetQuantity(), agent->DialogType);
        return agent != null && agent->DialogType == DiscardDialog
            && agent->DiscardDummyItem.GetBaseItemId() == stack.ItemId
            && agent->DiscardDummyItem.IsHighQuality() == stack.Hq
            && (int)agent->DiscardDummyItem.GetQuantity() == stack.Quantity;
    }

    public void Answer(bool yes) => SalePrompt.Answer(yes);

    /// <summary>Can't go on the market, an NPC pays nothing, and the game allows discarding it.</summary>
    public static bool IsWorthless(InventoryItem* slot, Item item)
        => item.RowId >= 20 && item.PriceLow == 0 && !item.IsIndisposable && !InventoryScanner.IsMarketable(slot, item);
}
