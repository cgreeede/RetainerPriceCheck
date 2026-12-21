using System.Linq;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Utility;
using Lumina.Excel;

namespace RetainerPriceCheck;

/// <summary>The game's yes/no window, as it appears around retainer sales.</summary>
public static unsafe class SalePrompt
{
    // "You won't be able to buy these back" when leaving a retainer after a sale.
    private const string BellDialogue = "custom/000/CmnDefRetainerCall_00010";
    private const uint BuybackText = 215;

    private static string? buybackText;

    public static bool IsOpen => Window() != null;

    /// <summary>True only for the buyback reminder, matched by the game's own text.</summary>
    public static bool IsBuybackReminder
    {
        get
        {
            var window = Window();
            if (window == null || window->PromptText == null)
                return false;

            buybackText ??= Plain(Plugin.DataManager.GetExcelSheet<RawRow>(name: BellDialogue)
                .GetRow(BuybackText).ReadStringColumn(1).ExtractText());
            var shown = Plain(window->PromptText->NodeText.AsReadOnlySeStringSpan().ExtractText());
            return buybackText.Length > 5 && shown == buybackText;
        }
    }

    /// <summary>The question's text as shown, or empty if none is open.</summary>
    public static string Text
    {
        get
        {
            var window = Window();
            return window == null || window->PromptText == null
                ? ""
                : window->PromptText->NodeText.AsReadOnlySeStringSpan().ExtractText().Replace("\n", " ").Trim();
        }
    }

    public static void Answer(bool yes)
    {
        var window = Window();
        if (window == null)
            return;

        var value = new AtkValue { Type = AtkValueType.Int, Int = yes ? 0 : 1 };
        ((AtkUnitBase*)window)->FireCallback(1, &value, true);
    }

    // Line breaks differ between the sheet and the window.
    private static string Plain(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static AddonSelectYesno* Window()
        => InventoryScanner.IsOpen("SelectYesno") ? (AddonSelectYesno*)Plugin.GameGui.GetAddonByName("SelectYesno").Address : null;
}
