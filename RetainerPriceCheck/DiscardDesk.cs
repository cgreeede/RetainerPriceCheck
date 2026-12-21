using System;
using System.Linq;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace RetainerPriceCheck;

/// <summary>Drives the game's own discard question.</summary>
public sealed unsafe class DiscardDesk : IDiscardDesk
{
    // "Discard [item]?" in the game's Addon text sheet.
    private const uint DiscardQuestion = 110;

    private static string? discardText;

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

    /// <summary>
    /// The open question is the game's "Discard ...?" and names this item. Matched on the text the player
    /// sees, since the copy of the item the game keeps for the question isn't reliably readable.
    /// </summary>
    public bool PromptIsFor(Stack stack)
    {
        var shown = SalePrompt.Text;
        // The question can use the item's name, its singular form or its plural form ("2 Sigmascape datalogs").
        string[] names = Plugin.DataManager.GetExcelSheet<Item>().TryGetRow(stack.ItemId, out var item)
            ? [item.Name.ExtractText().Trim(), item.Singular.ExtractText().Trim(), item.Plural.ExtractText().Trim()]
            : [];
        var name = names.Length > 0 ? names[0] : "";
        discardText ??= FixedText(Plugin.DataManager.GetExcelSheet<Addon>().GetRow(DiscardQuestion));
        var ok = name.Length > 0 && discardText.Length > 0
            && names.Any(n => n.Length > 0 && Squash(shown).Contains(Squash(n), StringComparison.OrdinalIgnoreCase))
            && Squash(shown).Contains(Squash(discardText), StringComparison.OrdinalIgnoreCase);
        Plugin.Log.Information("Discard: question \"{Shown}\" for {Name}: {Ok}", shown, name, ok ? "matches" : "doesn't match");
        return ok;
    }

    /// <summary>
    /// Drops spaces, line breaks and hyphens, and evens out quote marks. The game wraps long names onto a
    /// second line, and a word split there gets a hyphen.
    /// </summary>
    private static string Squash(string text)
        => string.Concat(text
            .Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '\u00AD' or '\u2010' or '\u2011')
                && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .Select(c => c switch { '\u2018' or '\u2019' => '\'', '\u201C' or '\u201D' => '"', _ => c }));

    /// <summary>The longest fixed piece of the question, such as "Discard" or "wirklich wegwerfen?".</summary>
    private static string FixedText(Addon row)
    {
        var longest = "";
        foreach (var payload in row.Text)
        {
            if (payload.Type != ReadOnlySePayloadType.Text)
                continue;
            var text = Encoding.UTF8.GetString(payload.Body.Span).Trim(' ', '?', '？', '。');
            if (text.Length > longest.Length)
                longest = text;
        }

        return longest;
    }

    public void Answer(bool yes) => SalePrompt.Answer(yes);

    /// <summary>Can't go on the market, an NPC pays nothing, and the game allows discarding it.</summary>
    public static bool IsWorthless(InventoryItem* slot, Item item)
        => item.RowId >= 20 && item.PriceLow == 0 && !item.IsIndisposable && !InventoryScanner.IsMarketable(slot, item);
}
