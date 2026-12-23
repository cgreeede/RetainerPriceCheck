using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace RetainerPriceCheck;

public sealed class MainWindow : Window
{
    private const string Everywhere = "Everywhere";

    private readonly Plugin plugin;
    private string filter = "";
    private string location = Everywhere;
    private bool hideVendor;
    private bool showUncertain;
    private readonly HashSet<(uint ItemId, bool Hq)> ticked = [];
    private Dictionary<(uint ItemId, bool Hq), long> toConfirm = [];
    private string confirmText = "";

    private static readonly string[] ActionNames =
        ["List for sale", "Update prices", "Sell to NPC", "Withdraw", "Condense", "Discard"];

    private int action;
    private readonly HashSet<Stack> discardTicked = [];
    private List<Stack> discardToConfirm = [];

    // NPC sales start ticked unless the market looks much better. This holds the ones you flipped.
    private readonly HashSet<(uint ItemId, bool Hq)> npcFlipped = [];
    private Dictionary<(uint ItemId, bool Hq), long> npcToConfirm = [];

    // Price changes start ticked unless they cut a price by more than half. This holds the ones you flipped.
    private readonly HashSet<(uint ItemId, bool Hq, long OldPrice, int Quantity)> flipped = [];
    private Dictionary<(uint ItemId, bool Hq, long OldPrice, int Quantity), long> changesToConfirm = [];
    private bool jumpToSettings;
    private string? copied;
    private DateTime copiedAt;

    public MainWindow(Plugin plugin) : base("Retainer Price Check###RetainerPriceCheck")
    {
        this.plugin = plugin;
        Size = new Vector2(980, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(640, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void OpenSettings()
    {
        IsOpen = true;
        jumpToSettings = true;
    }

    public override void Draw()
    {
        if (!Plugin.PlayerState.IsLoaded)
        {
            ImGui.Text("Log in to a character first.");
            return;
        }

        DrawHeader();

        using var tabs = ImRaii.TabBar("tabs");
        if (!tabs.Success)
            return;

        using (var tab = ImRaii.TabItem("To sell"))
        {
            if (tab.Success)
                DrawTable("sell", plugin.ToSell, false);
        }

        using (var tab = ImRaii.TabItem("Already listed"))
        {
            if (tab.Success)
                DrawTable("listed", plugin.Listed, true);
        }

        using (var tab = ImRaii.TabItem("Actions"))
        {
            if (tab.Success)
                DrawActions();
        }

        using (var tab = ImRaii.TabItem("Retainers"))
        {
            if (tab.Success)
                DrawRetainers();
        }

        var flags = jumpToSettings ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        jumpToSettings = false;
        using (var tab = ImRaii.TabItem("Settings", flags))
        {
            if (tab.Success)
                DrawSettings();
        }
    }

    private void DrawHeader()
    {
        var market = plugin.Market;
        using (ImRaii.Disabled(market.Busy))
        {
            if (ImGui.Button("Refresh prices"))
                plugin.RefreshPrices(true);
        }

        ImGui.SameLine();
        if (plugin.Working)
        {
            if (ImGui.Button("Stop"))
                plugin.Cancel();
        }
        else
        {
            using (ImRaii.Disabled(!plugin.CanStart))
            {
                if (ImGui.Button("Scan all retainers"))
                    plugin.ScanAll();
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Use this while the retainer list is open at a summoning bell.");
        }

        ImGui.SameLine();
        if (market.Busy)
            ImGui.Text($"Checking {market.Done} of {market.Total} items...");
        else if (market.Error is { } error)
            ImGui.TextColored(ImGuiColors.DalamudRed, error);
        else if (copied is not null && DateTime.UtcNow - copiedAt < TimeSpan.FromSeconds(3))
            ImGui.TextColored(ImGuiColors.HealerGreen, $"Copied {copied}");
        else
            ImGui.Text($"Prices for {Plugin.PlayerState.HomeWorld.ValueNullable?.Name.ToString()}. Click an item to copy its price.");

        if (plugin.Status is { } status)
            ImGui.Text(status);

        if (plugin.Scanner.Unscanned.Count > 0 && !plugin.Working)
            ImGui.TextColored(ImGuiColors.DalamudYellow,
                $"Not scanned yet: {string.Join(", ", plugin.Scanner.Unscanned)}. Press Scan all retainers at a summoning bell.");
    }

    private void DrawTable(string id, List<Row> source, bool listed)
    {
        var scale = ImGuiHelpers.GlobalScale;

        ImGui.SetNextItemWidth(200 * scale);
        ImGui.InputTextWithHint("##filter", "Search items", ref filter, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180 * scale);
        using (var combo = ImRaii.Combo("##location", location))
        {
            if (combo.Success)
            {
                foreach (var name in source.Select(r => r.Location).Distinct().Prepend(Everywhere))
                {
                    if (ImGui.Selectable(name, name == location))
                        location = name;
                }
            }
        }

        ImGui.SameLine();
        ImGui.Checkbox("Hide items better sold to an NPC", ref hideVendor);

        var rows = source
            .Where(r => location == Everywhere || r.Location == location)
            .Where(r => filter.Length == 0 || r.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
            .Where(r => !hideVendor || r.Suggestion?.Advice != Advice.Vendor)
            .ToList();

        var total = rows.Where(r => r.Suggestion is { Advice: Advice.Sell or Advice.Wait })
            .Sum(r => Pricing.AfterTax(r.Suggestion!.Price * r.Quantity));
        ImGui.Text($"{rows.Count} items, worth about {total:N0} gil after tax");

        if (rows.Count == 0)
        {
            ImGui.TextWrapped(listed
                ? "Nothing here. Press Scan all retainers at a summoning bell to load what they have listed."
                : "Nothing here. Press Scan all retainers at a summoning bell to load their items.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Sortable | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.Hideable | ImGuiTableFlags.BordersInnerV;
        using var table = ImRaii.Table(id, listed ? 10 : 9, flags);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3, 0);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45 * scale, 1);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 1.4f, 2);
        if (listed)
            ImGui.TableSetupColumn("My price", ImGuiTableColumnFlags.WidthFixed, 85 * scale, 3);
        ImGui.TableSetupColumn("Suggested", ImGuiTableColumnFlags.WidthFixed, 85 * scale, 4);
        ImGui.TableSetupColumn("Typical sale", ImGuiTableColumnFlags.WidthFixed, 85 * scale, 5);
        ImGui.TableSetupColumn("Lowest now", ImGuiTableColumnFlags.WidthFixed, 85 * scale, 6);
        ImGui.TableSetupColumn("Sold/day", ImGuiTableColumnFlags.WidthFixed, 65 * scale, 7);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort
            | ImGuiTableColumnFlags.PreferSortDescending, 95 * scale, 8);
        ImGui.TableSetupColumn("Advice", ImGuiTableColumnFlags.WidthFixed, 130 * scale, 9);
        ImGui.TableHeadersRow();

        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount > 0)
            rows = Sort(rows, specs.Specs.ColumnUserID, specs.Specs.SortDirection == ImGuiSortDirection.Descending);

        for (var i = 0; i < rows.Count; i++)
        {
            using var _ = ImRaii.PushId(i);
            DrawRow(rows[i], listed);
        }
    }

    private void DrawRow(Row row, bool listed)
    {
        var s = row.Suggestion;
        var size = new Vector2(ImGui.GetTextLineHeight() * 1.3f);

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var clicked = ImGui.Selectable("##row", false, ImGuiSelectableFlags.SpanAllColumns, new Vector2(0, size.Y));
        var hovered = ImGui.IsItemHovered();
        ImGui.SameLine();
        ImGui.Image(Plugin.Textures.GetFromGameIcon(new GameIconLookup(row.Icon, row.Hq)).GetWrapOrEmpty().Handle, size);
        ImGui.SameLine();
        ImGui.Text(row.Hq ? $"{row.Name} (HQ)" : row.Name);

        Cell(row.Quantity.ToString("N0"));
        Cell(row.Location);
        if (listed)
            Cell(Gil(row.MyPrice));
        Cell(Gil(s?.Price));
        Cell(Gil(s?.Typical));
        Cell(Gil(s?.Lowest));
        Cell(s is { SaleCount: > 0 } ? s.UnitsPerDay.ToString("0.#") : "-");
        Cell(Gil(s?.Price * row.Quantity));

        ImGui.TableNextColumn();
        var (text, color) = Describe(row, listed);
        ImGui.TextColored(color, text);

        if (clicked && s is { Price: > 0 })
        {
            ImGui.SetClipboardText(s.Price.ToString());
            copied = $"{s.Price:N0} for {row.Name}";
            copiedAt = DateTime.UtcNow;
        }

        if (hovered && s is not null && row.Market is not null)
            DrawTooltip(row, s, row.Market);
    }

    private static void DrawTooltip(Row row, Suggestion s, MarketData market)
    {
        using var tooltip = ImRaii.Tooltip();
        using var wrap = ImRaii.TextWrapPos(420 * ImGuiHelpers.GlobalScale);

        ImGui.TextWrapped(s.Reason);
        ImGui.Separator();
        ImGui.Text($"Confidence: {s.Confidence} ({s.SaleCount} sales)");
        if (s.DaysToSell is { } days)
            ImGui.Text($"All {row.Quantity:N0} should sell in about {(days < 1 ? "a day or less" : $"{days:0.#} days")}");
        ImGui.Text(market.LastUpload is { } upload ? $"Market data from {Ago(upload.UtcDateTime)}" : "No market data for this world");

        var sales = market.Sales.Where(x => x.Hq == row.Hq).OrderByDescending(x => x.Time).Take(6).ToList();
        if (sales.Count > 0)
        {
            ImGui.Separator();
            ImGui.Text("Recent sales");
            foreach (var sale in sales)
                ImGui.Text($"  {sale.Price:N0} x{sale.Quantity}, {Ago(sale.Time.UtcDateTime)}");
        }

        var listings = market.Listings.OrderBy(x => x.Price).Take(6).ToList();
        if (listings.Count > 0)
        {
            ImGui.Separator();
            ImGui.Text("Listed now");
            foreach (var l in listings)
                ImGui.Text($"  {l.Price:N0} x{l.Quantity}{(l.Hq ? " HQ" : "")}, {l.RetainerName}");
        }
    }

    private static (string, Vector4) Describe(Row row, bool listed)
    {
        if (row.Suggestion is not { } s)
            return ("Waiting for data", ImGuiColors.DalamudGrey);

        switch (s.Advice)
        {
            case Advice.NoData: return ("No data", ImGuiColors.DalamudGrey);
            case Advice.Vendor: return ("Sell to NPC", ImGuiColors.DalamudOrange);
            case Advice.Wait: return ("Hold for now", ImGuiColors.DalamudYellow);
        }

        if (listed && row.MyPrice > 0)
        {
            if (row.MyPrice > s.Price)
                return ("Lower price", ImGuiColors.DalamudYellow);
            return row.MyPrice < s.Price * 0.95
                ? ("Could raise", ImGuiColors.ParsedBlue)
                : ("Good price", ImGuiColors.HealerGreen);
        }

        return s.Confidence >= Confidence.Medium
            ? ("Sell", ImGuiColors.HealerGreen)
            : ("Sell (few sales)", ImGuiColors.DalamudGrey);
    }

    private static List<Row> Sort(List<Row> rows, uint column, bool descending)
    {
        Func<Row, IComparable> key = column switch
        {
            1 => r => r.Quantity,
            2 => r => r.Location,
            3 => r => r.MyPrice,
            4 => r => r.Suggestion?.Price ?? 0,
            5 => r => r.Suggestion?.Typical ?? 0,
            6 => r => r.Suggestion?.Lowest ?? 0,
            7 => r => r.Suggestion?.UnitsPerDay ?? 0,
            8 => r => (r.Suggestion?.Price ?? 0) * r.Quantity,
            9 => r => r.Suggestion?.Advice ?? Advice.NoData,
            _ => r => r.Name,
        };
        return (descending ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(r => r.Name).ToList();
    }

    private void DrawActions()
    {
        var scale = ImGuiHelpers.GlobalScale;
        using (var list = ImRaii.Child("actionlist", new Vector2(130 * scale, 0), true))
        {
            if (list.Success)
            {
                for (var i = 0; i < ActionNames.Length; i++)
                {
                    if (ImGui.Selectable(ActionNames[i], action == i))
                        action = i;
                }
            }
        }

        ImGui.SameLine();
        using var body = ImRaii.Child("actionbody", Vector2.Zero, false);
        if (!body.Success)
            return;

        switch (action)
        {
            case 0: DrawListing(); break;
            case 1: DrawReprice(); break;
            case 2: DrawNpc(); break;
            case 3: DrawWithdraw(); break;
            case 4: DrawCondense(); break;
            default: DrawDiscard(); break;
        }
    }

    private unsafe void DrawDiscard()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TextWrapped("Throws away items in your bags and armoury chest that can't go on the market and that an NPC won't buy. "
            + "Nothing starts ticked, so only what you tick is discarded. To clear such items off your retainers, withdraw them first "
            + "(Withdraw, \"Can't go on the market\").");
        ImGui.TextColored(ImGuiColors.DalamudYellow, "Discarded items are gone for good.");
        if (plugin.Status is { } discardStatus)
            ImGui.TextWrapped(discardStatus);

        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var candidates = new List<(Stack Stack, string Name, string Where, bool Gear, bool Collectable)>();
        foreach (var stack in Slots.Read(CondenseSteps.Carried))
        {
            if (sheet.TryGetRow(stack.ItemId, out var item) && DiscardDesk.IsWorthless(Slots.Get(stack), item))
                candidates.Add((stack, item.Name.ToString(), InventoryScanner.Bags.Contains((FFXIVClientStructs.FFXIV.Client.Game.InventoryType)stack.Container)
                    ? "Bags" : "Armoury", item.EquipSlotCategory.RowId != 0, Slots.Get(stack)->IsCollectable()));
        }

        candidates = candidates.OrderBy(c => c.Gear).ThenBy(c => c.Name).ToList();
        discardTicked.IntersectWith(candidates.Select(c => c.Stack));

        if (ImGui.Button("Tick all except gear and collectables"))
            discardTicked.UnionWith(candidates.Where(c => !c.Gear && !c.Collectable).Select(c => c.Stack));
        ImGui.SameLine();
        if (ImGui.Button("Untick all"))
            discardTicked.Clear();
        ImGui.SameLine();

        var problem = plugin.DiscardBlocked() is { } blocked ? blocked
            : candidates.Count == 0 ? "Nothing to discard."
            : discardTicked.Count == 0 ? "Tick at least one item."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("Discard ticked items..."))
            {
                discardToConfirm = candidates.Select(c => c.Stack).Where(discardTicked.Contains).ToList();
                confirmText = $"Discard {discardToConfirm.Count} stacks ({discardToConfirm.Sum(s => s.Quantity):N0} items)?";
                ImGui.OpenPopup("confirmdiscard");
            }
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        using (var popup = ImRaii.Popup("confirmdiscard"))
        {
            if (popup.Success)
            {
                ImGui.Text(confirmText);
                ImGui.TextColored(ImGuiColors.DalamudRed, "This can't be undone.");
                if (plugin.DiscardBlocked() is { } stillBlocked)
                    ImGui.TextColored(ImGuiColors.DalamudYellow, stillBlocked);
                if (plugin.DiscardBlocked() is null && ImGui.Button("Discard them"))
                {
                    plugin.Discard(discardToConfirm);
                    discardTicked.Clear();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    ImGui.CloseCurrentPopup();
            }
        }

        using var table = ImRaii.Table("discard", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthFixed, 70 * scale);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45 * scale);
        ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthFixed, 160 * scale);
        ImGui.TableHeadersRow();

        foreach (var c in candidates)
        {
            var on = discardTicked.Contains(c.Stack);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(plugin.Working))
            {
                if (ImGui.Checkbox($"{c.Name}{(c.Stack.Hq ? " (HQ)" : "")}###{c.Stack}", ref on))
                {
                    if (on)
                        discardTicked.Add(c.Stack);
                    else
                        discardTicked.Remove(c.Stack);
                }
            }

            Cell(c.Where);
            Cell(c.Stack.Quantity.ToString("N0"));
            ImGui.TableNextColumn();
            if (c.Collectable)
                ImGui.TextColored(ImGuiColors.DalamudOrange, "Collectable: can be turned in");
            else if (c.Gear)
                ImGui.TextColored(ImGuiColors.DalamudOrange, "Gear: check glamour first");
        }
    }

    private void DrawWithdraw()
    {
        ImGui.TextWrapped("Takes the kinds of items you tick out of your retainers and puts them in your bags, most valuable "
            + "first on each retainer, until your bags are full. It never sells or discards anything. Items already listed on "
            + "the market and crystals stay where they are.");
        ImGui.Spacing();

        var counts = plugin.Withdrawable.GroupBy(r => Categories.Of(r.Suggestion)).ToDictionary(g => g.Key, g => g.Count());
        Choice(Category.SellToNpc, "Sell to NPC", "An NPC pays as much as the market after tax.");
        Choice(Category.Sell, "Sell on the market", "Priced and ready to list.");
        Choice(Category.Hold, "Hold for now", "Cheaper stock needs to sell first.");
        Choice(Category.NoPrice, "No price found", "No recent sales or listings, or not checked yet.");
        Choice(Category.NotMarketable, "Can't go on the market", "Bound, collectable or untradable items, such as used gear.");

        ImGui.Spacing();
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("Bag slots to keep empty", ref plugin.Config.KeepFreeSlots, 0, 139))
        {
            plugin.Config.KeepFreeSlots = Math.Clamp(plugin.Config.KeepFreeSlots, 0, 139);
            plugin.Config.Save();
        }

        var free = Math.Max(0, Slots.FreeInBags() - plugin.Config.KeepFreeSlots);
        ImGui.Text($"Room for {free} stacks");
        ImGui.Spacing();

        var problem = plugin.Scanner.Snapshots(Plugin.PlayerState.ContentId).Count == 0 ? "Scan your retainers first."
            : plugin.Working ? "Already working through your retainers."
            : plugin.Market.Busy ? "Waiting for prices."
            : plugin.Config.Withdraw == Category.None ? "Tick at least one kind of item."
            : free == 0 ? "No bag space to use."
            : !plugin.CanStart ? "Open the retainer list at a summoning bell."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("Withdraw from all retainers"))
                plugin.Withdraw();
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        void Choice(Category category, string label, string detail)
        {
            var on = plugin.Config.Withdraw.HasFlag(category);
            var count = category == Category.NotMarketable ? "" : $" ({counts.GetValueOrDefault(category)})";
            using (ImRaii.Disabled(plugin.Working))
            {
                if (ImGui.Checkbox($"{label}{count}###{category}", ref on))
                {
                    plugin.Config.Withdraw ^= category;
                    plugin.Config.Save();
                }
            }

            ImGui.SameLine();
            ImGui.TextDisabled(detail);
        }
    }

    private sealed record Offer(uint ItemId, bool Hq, string Name, int Quantity, long Price, double PerDay, string Reason, string Where, Row First);

    private void DrawListing()
    {
        var config = plugin.Config;
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TextWrapped("Tick what you want on the market board. Items are listed at the price shown here, most valuable first, "
            + $"up to 20 per retainer. Listings worth less than {config.MinListingTotal:N0} gil in total are skipped. "
            + "If the game shows a different price at any point, it stops.");

        using (ImRaii.Disabled(plugin.Working))
        {
            if (ImGui.RadioButton("From my bags", config.ListFromBags))
                SetSource(true);
            ImGui.SameLine();
            if (ImGui.RadioButton("From each retainer's own items", !config.ListFromBags))
                SetSource(false);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("If a retainer's sell list fills up, the rest of their ticked items are carried in your bags "
                    + "to retainers with free slots and listed there.");
        }

        ImGui.SetNextItemWidth(150 * scale);
        if (ImGui.SliderInt("Most per listing", ref config.MaxListingQuantity, 1, 99))
        {
            config.MaxListingQuantity = Math.Clamp(config.MaxListingQuantity, 1, 99);
            config.Save();
        }

        ImGui.SameLine();
        ImGui.Checkbox("Show uncertain prices", ref showUncertain);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Also shows items with few recent sales, or market data older than two days. Check these yourself.");

        var now = DateTimeOffset.UtcNow;
        var offers = plugin.ToSell
            .Where(r => r.ItemId >= 20 && r.Location == Plugin.BagsName == config.ListFromBags)
            .Where(r => r is { Suggestion: { Advice: Advice.Sell or Advice.Wait, Price: > 0 and <= Lister.MaxPrice } s, Market: { } m }
                && (showUncertain || Pricing.IsReliable(s with { Advice = Advice.Sell }, m, now)))
            .Where(r => r.Suggestion!.Price * Math.Min(r.Quantity, config.MaxListingQuantity) >= config.MinListingTotal)
            .GroupBy(r => (r.ItemId, r.Hq))
            .Select(g => new Offer(g.Key.ItemId, g.Key.Hq, g.First().Name, g.Sum(r => r.Quantity),
                g.First().Suggestion!.Price, g.First().Suggestion!.UnitsPerDay, g.First().Suggestion!.Reason,
                string.Join(", ", g.Select(r => r.Location).Distinct()), g.First()))
            .OrderByDescending(o => o.Price * o.Quantity)
            .ToList();
        var chosen = offers.Where(o => ticked.Contains((o.ItemId, o.Hq))).ToList();

        if (ImGui.Button("Tick all"))
            ticked.UnionWith(offers.Select(o => (o.ItemId, o.Hq)));
        ImGui.SameLine();
        if (ImGui.Button("Untick all"))
            ticked.Clear();
        ImGui.SameLine();

        var problem = plugin.Scanner.Snapshots(Plugin.PlayerState.ContentId).Count == 0 ? "Scan your retainers first."
            : plugin.Working ? "Already working through your retainers."
            : plugin.Market.Busy ? "Waiting for prices."
            : chosen.Count == 0 ? "Tick at least one item."
            : !plugin.CanStart ? "Open the retainer list at a summoning bell."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("List ticked items..."))
            {
                // Fixed now, so what gets listed is exactly what was on screen.
                toConfirm = chosen.ToDictionary(o => (o.ItemId, o.Hq), o => o.Price);
                confirmText = $"List {chosen.Count} kinds of items, worth up to {chosen.Sum(o => o.Price * o.Quantity):N0} gil before tax?";
                ImGui.OpenPopup("confirm");
            }
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        using (var popup = ImRaii.Popup("confirm"))
        {
            if (popup.Success)
            {
                ImGui.Text(confirmText);
                if (ImGui.Button("List them"))
                {
                    plugin.ListForSale(toConfirm);
                    ticked.Clear();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    ImGui.CloseCurrentPopup();
            }
        }

        using var table = ImRaii.Table("offers", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV
            | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.Resizable);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3, 0);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 1.5f, 1);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 55 * scale, 2);
        ImGui.TableSetupColumn("Price each", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 90 * scale, 3);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort
            | ImGuiTableColumnFlags.PreferSortDescending, 100 * scale, 4);
        ImGui.TableSetupColumn("Sold/day", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 70 * scale, 5);
        ImGui.TableSetupColumn("Advice", ImGuiTableColumnFlags.WidthFixed, 115 * scale, 6);
        ImGui.TableHeadersRow();

        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount > 0)
        {
            var descending = specs.Specs.SortDirection == ImGuiSortDirection.Descending;
            Func<Offer, IComparable> key = specs.Specs.ColumnUserID switch
            {
                1 => o => o.Where,
                2 => o => o.Quantity,
                3 => o => o.Price,
                4 => o => o.Price * o.Quantity,
                5 => o => o.PerDay,
                6 => o => Describe(o.First, false).Item1,
                _ => o => o.Name,
            };
            offers = (descending ? offers.OrderByDescending(key) : offers.OrderBy(key)).ThenBy(o => o.Name).ThenBy(o => o.Hq).ToList();
        }

        foreach (var offer in offers)
        {
            var key = (offer.ItemId, offer.Hq);
            var on = ticked.Contains(key);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Checkbox($"{offer.Name}{(offer.Hq ? " (HQ)" : "")}###{offer.ItemId}{offer.Hq}", ref on))
            {
                if (on)
                    ticked.Add(key);
                else
                    ticked.Remove(key);
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(offer.Reason);
            Cell(offer.Where);
            Cell(offer.Quantity.ToString("N0"));
            Cell(Gil(offer.Price));
            Cell(Gil(offer.Price * offer.Quantity));
            Cell(offer.PerDay.ToString("0.#"));
            ImGui.TableNextColumn();
            var (advice, adviceColor) = Describe(offer.First, false);
            ImGui.TextColored(adviceColor, advice);
        }

        void SetSource(bool bags)
        {
            config.ListFromBags = bags;
            config.Save();
            ticked.Clear();
        }
    }

    private void DrawNpc()
    {
        var config = plugin.Config;
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.TextWrapped("Has your retainers sell items to an NPC. Tick which advice to include, then untick anything you want to keep. "
            + "Items the market would pay much more for start unticked. Sales can't be undone once the retainer leaves.");

        using (ImRaii.Disabled(plugin.Working))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text("Advice:");
            Group(AdviceGroup.SellToNpc, "Sell to NPC");
            Group(AdviceGroup.SellFewSales, "Sell (few sales)");
            Group(AdviceGroup.Sell, "Sell");
            Group(AdviceGroup.Hold, "Hold for now");
            Group(AdviceGroup.NoData, "No data");

            ImGui.AlignTextToFramePadding();
            ImGui.Text("From:");
            ImGui.SameLine();
            if (ImGui.Checkbox("My retainers", ref config.NpcFromRetainers))
                config.Save();
            ImGui.SameLine();
            if (ImGui.Checkbox("My bags", ref config.NpcFromBags))
                config.Save();
        }

        var offers = plugin.ToSell
            .Where(r => r.ItemId >= 20 && (r.Location == Plugin.BagsName ? config.NpcFromBags : config.NpcFromRetainers))
            .Where(r => (AdviceGroups.Of(r.Suggestion) & config.NpcGroups) != 0)
            .GroupBy(r => (r.ItemId, r.Hq))
            .Select(g => (g.Key, First: g.First(), Quantity: g.Sum(r => r.Quantity), Each: Plugin.NpcPrice(g.Key.ItemId, g.Key.Hq),
                Where: string.Join(", ", g.Select(r => r.Location).Distinct())))
            .Where(o => o.Each > 0)
            .Select(o => (o.Key, o.First, o.Quantity, o.Each, o.Where, Npc: o.Each * o.Quantity,
                Market: Pricing.AfterTax(o.First.Suggestion!.Price * o.Quantity)))
            .OrderByDescending(o => o.Market - o.Npc)
            .ToList();

        var chosen = offers.Where(o => AdviceGroups.LooksTooGood(o.Npc, o.Market) == npcFlipped.Contains(o.Key)).ToList();
        ImGui.Text($"{chosen.Count} of {offers.Count} ticked. An NPC pays {chosen.Sum(o => o.Npc):N0} gil, the market about {chosen.Sum(o => o.Market):N0} after tax.");

        var problem = plugin.Scanner.Snapshots(Plugin.PlayerState.ContentId).Count == 0 ? "Scan your retainers first."
            : plugin.Working ? "Already working through your retainers."
            : plugin.Market.Busy ? "Waiting for prices."
            : offers.Count == 0 ? "Nothing matches."
            : chosen.Count == 0 ? "Tick at least one item."
            : !plugin.CanStart ? "Open the retainer list at a summoning bell."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("Sell ticked items to NPC..."))
            {
                npcToConfirm = chosen.ToDictionary(o => o.Key, o => o.Each);
                confirmText = $"Sell {chosen.Count} kinds of items ({chosen.Sum(o => o.Quantity):N0} in total) to an NPC for {chosen.Sum(o => o.Npc):N0} gil?";
                ImGui.OpenPopup("confirmnpc");
            }
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        using (var popup = ImRaii.Popup("confirmnpc"))
        {
            if (popup.Success)
            {
                ImGui.Text(confirmText);
                ImGui.TextColored(ImGuiColors.DalamudYellow, "You can't get these back once the retainer leaves.");
                if (ImGui.Button("Sell them"))
                {
                    plugin.SellToNpc(npcToConfirm);
                    npcFlipped.Clear();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    ImGui.CloseCurrentPopup();
            }
        }

        using var table = ImRaii.Table("npc", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 1.5f);
        ImGui.TableSetupColumn("Advice", ImGuiTableColumnFlags.WidthFixed, 115 * scale);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 50 * scale);
        ImGui.TableSetupColumn("NPC total", ImGuiTableColumnFlags.WidthFixed, 85 * scale);
        ImGui.TableSetupColumn("Market total", ImGuiTableColumnFlags.WidthFixed, 95 * scale);
        ImGui.TableHeadersRow();

        foreach (var offer in offers)
        {
            var tooGood = AdviceGroups.LooksTooGood(offer.Npc, offer.Market);
            var on = tooGood == npcFlipped.Contains(offer.Key);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Checkbox($"{offer.First.Name}{(offer.Key.Hq ? " (HQ)" : "")}###{offer.Key}", ref on) && !npcFlipped.Remove(offer.Key))
                npcFlipped.Add(offer.Key);
            if (ImGui.IsItemHovered())
                DrawTooltip(offer.First, offer.First.Suggestion!, offer.First.Market!);

            Cell(offer.Where);
            ImGui.TableNextColumn();
            var (text, color) = Describe(offer.First, false);
            ImGui.TextColored(color, text);
            Cell(offer.Quantity.ToString("N0"));
            Cell(Gil(offer.Npc));
            ImGui.TableNextColumn();
            if (tooGood)
                ImGui.TextColored(ImGuiColors.DalamudRed, Gil(offer.Market));
            else
                ImGui.Text(Gil(offer.Market));
        }

        void Group(AdviceGroup group, string label)
        {
            var on = config.NpcGroups.HasFlag(group);
            ImGui.SameLine();
            if (ImGui.Checkbox($"{label}###{group}", ref on))
            {
                config.NpcGroups ^= group;
                config.Save();
            }
        }
    }

    private void DrawReprice()
    {
        var config = plugin.Config;
        var scale = ImGuiHelpers.GlobalScale;
        var min = config.MinListingTotal;
        ImGui.TextWrapped("Changes items you already have listed to the suggested price, and takes listings worth less than "
            + $"{min:N0} gil in total off the market, back into that retainer's inventory. Untick anything you want to leave "
            + "alone. Cuts of more than half start unticked so you can check them first.");

        using (ImRaii.Disabled(plugin.Working))
        {
            if (ImGui.Checkbox("Also raise prices that are too low", ref config.RaisePrices))
                config.Save();
            ImGui.SameLine();
            if (ImGui.Checkbox($"Take listings under {min:N0} gil off the market", ref config.RemoveSmallListings))
                config.Save();
            ImGui.SameLine();
            if (ImGui.Checkbox("Sell listings marked \"Sell to NPC\" to an NPC", ref config.VendorListed))
                config.Save();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Takes them off the market, then that retainer sells them to an NPC. Other stacks of the same "
                    + "item in that retainer's inventory are sold too. Sales can't be undone once the retainer leaves.");
        }

        ImGui.SameLine();
        ImGui.Checkbox("Show uncertain prices", ref showUncertain);

        var now = DateTimeOffset.UtcNow;
        var changes = plugin.Listed
            .Where(r => r.MyPrice > 0)
            .Select(r => (Row: r, New: Target(r)))
            .Where(c => c.New is not null)
            .GroupBy(c => (c.Row.ItemId, c.Row.Hq, c.Row.MyPrice, c.Row.Quantity))
            .Select(g => (g.Key, First: g.First().Row, New: g.First().New!.Value, Count: g.Count(),
                Where: string.Join(", ", g.Select(c => c.Row.Location).Distinct())))
            .OrderBy(c => c.New <= 0 ? c.New : 1).ThenBy(c => c.First.Name)
            .ToList();

        bool IsOn((uint, bool, long OldPrice, int) key, long price)
            => (price <= 0 || price * 2 >= key.OldPrice) != flipped.Contains(key);
        var chosen = changes.Where(c => IsOn(c.Key, c.New)).ToList();
        var removing = chosen.Where(c => c.New == 0).Sum(c => c.Count);
        var vendoring = chosen.Where(c => c.New == Plugin.SellToVendor).Sum(c => c.Count);
        var repricing = chosen.Where(c => c.New > 0).Sum(c => c.Count);

        var problem = plugin.Listed.Count == 0 ? "Scan your retainers first."
            : plugin.Working ? "Already working through your retainers."
            : plugin.Market.Busy ? "Waiting for prices."
            : changes.Count == 0 ? "Nothing needs changing."
            : chosen.Count == 0 ? "Tick at least one item."
            : !plugin.CanStart ? "Open the retainer list at a summoning bell."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("Apply ticked changes..."))
            {
                // Fixed now, so each listing changes to exactly what was on screen.
                changesToConfirm = chosen.ToDictionary(c => c.Key, c => c.New);
                var parts = new List<string>();
                if (repricing > 0)
                    parts.Add($"change the price of {repricing} listings");
                if (removing > 0)
                    parts.Add($"take {removing} listings off the market");
                if (vendoring > 0)
                    parts.Add($"sell {vendoring} listings to an NPC");
                var sentence = string.Join(" and ", parts);
                confirmText = $"{char.ToUpper(sentence[0])}{sentence[1..]}?";
                ImGui.OpenPopup("confirmprices");
            }
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        using (var popup = ImRaii.Popup("confirmprices"))
        {
            if (popup.Success)
            {
                ImGui.Text(confirmText);
                if (changesToConfirm.ContainsValue(Plugin.SellToVendor))
                    ImGui.TextColored(ImGuiColors.DalamudYellow, "NPC sales can't be undone once the retainer leaves.");
                if (ImGui.Button("Apply"))
                {
                    plugin.UpdatePrices(changesToConfirm);
                    flipped.Clear();
                    ImGui.CloseCurrentPopup();
                }

                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                    ImGui.CloseCurrentPopup();
            }
        }

        using var table = ImRaii.Table("changes", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV);
        if (!table.Success)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 1.5f);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45 * scale);
        ImGui.TableSetupColumn("Price now", ImGuiTableColumnFlags.WidthFixed, 85 * scale);
        ImGui.TableSetupColumn("New price", ImGuiTableColumnFlags.WidthFixed, 85 * scale);
        ImGui.TableSetupColumn("Change", ImGuiTableColumnFlags.WidthFixed, 65 * scale);
        ImGui.TableHeadersRow();

        foreach (var change in changes)
        {
            var on = IsOn(change.Key, change.New);
            var name = change.First.Hq ? $"{change.First.Name} (HQ)" : change.First.Name;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Checkbox($"{name}{(change.Count > 1 ? $" x{change.Count} listings" : "")}###{change.Key}", ref on) && !flipped.Remove(change.Key))
                flipped.Add(change.Key);
            if (ImGui.IsItemHovered() && change.First is { Suggestion: { } s, Market: { } m })
                DrawTooltip(change.First, s, m);

            Cell(change.Where);
            Cell(change.Key.Quantity.ToString("N0"));
            Cell(Gil(change.Key.MyPrice));
            ImGui.TableNextColumn();
            if (change.New <= 0)
            {
                ImGui.TextColored(ImGuiColors.DalamudOrange, change.New == 0 ? "Take off" : "Sell to NPC");
                ImGui.TableNextColumn();
                ImGui.TextDisabled("-");
                continue;
            }

            ImGui.Text(Gil(change.New));
            var percent = (change.New - change.Key.MyPrice) * 100.0 / change.Key.MyPrice;
            ImGui.TableNextColumn();
            ImGui.TextColored(percent < -50 ? ImGuiColors.DalamudRed : percent < 0 ? ImGuiColors.DalamudYellow : ImGuiColors.HealerGreen,
                $"{percent:+0;-0;0}%");
        }

        // 0 means take it off the market, SellToVendor also sells it to an NPC, and null leaves it alone.
        long? Target(Row r)
        {
            if (config.VendorListed && r.Suggestion is { Advice: Advice.Vendor } && Plugin.NpcPrice(r.ItemId, r.Hq) > 0)
                return Plugin.SellToVendor;

            var remove = config.RemoveSmallListings ? 0L : (long?)null;
            if (r.MyPrice * r.Quantity < min)
                return remove;

            if (r is not { Suggestion: { } s, Market: { } m } || !(showUncertain || Pricing.IsReliable(s, m, now)))
                return null;

            var price = Pricing.NewPrice(r.MyPrice, s, config.RaisePrices);
            if (price is null or > Lister.MaxPrice)
                return null;
            return price * r.Quantity < min ? remove : price;
        }
    }

    private void DrawCondense()
    {
        ImGui.TextWrapped("Moves everything stored on some retainers onto the others, for example before you stop paying for "
            + "extra ones. Tick the retainers to empty. It carries items over in your bags, in as many trips as needed, and "
            + "leaves what you already carry alone.");
        ImGui.Spacing();

        var config = plugin.Config;
        var retainers = plugin.Scanner.Snapshots(Plugin.PlayerState.ContentId);
        foreach (var (id, r) in retainers)
        {
            var empty = config.Emptying.Contains(id);
            using (ImRaii.Disabled(plugin.Working))
            {
                if (ImGui.Checkbox($"{r.Name}###{id}", ref empty))
                {
                    if (empty)
                        config.Emptying.Add(id);
                    else
                        config.Emptying.Remove(id);
                    config.Save();
                }
            }

            ImGui.SameLine();
            ImGui.TextDisabled(r.UsedSlots < 0 ? "needs a new scan" : $"{r.UsedSlots} of {RetainerSnapshot.Capacity} slots used");
        }

        var emptying = retainers.Where(r => config.Emptying.Contains(r.Key)).Select(r => r.Value).ToList();
        var keeping = retainers.Where(r => !config.Emptying.Contains(r.Key)).Select(r => r.Value).ToList();
        var moving = emptying.Sum(r => Math.Max(0, r.UsedSlots));
        var room = keeping.Sum(r => RetainerSnapshot.Capacity - Math.Max(0, r.UsedSlots));

        ImGui.Spacing();
        if (emptying.Count > 0)
        {
            if (moving > room)
                ImGui.TextColored(ImGuiColors.DalamudYellow,
                    $"{moving} stacks to move but only {room} free slots, so about {moving - room} won't fit. Sell or clear some first.");
            else
                ImGui.Text($"{moving} stacks to move, {room} free slots on the retainers you're keeping.");
        }

        var problem = retainers.Count == 0 || retainers.Values.Any(r => r.UsedSlots < 0) ? "Scan your retainers first."
            : plugin.Working ? "Already working through your retainers."
            : emptying.Count == 0 ? "Tick at least one retainer to empty."
            : keeping.Count == 0 ? "Leave at least one retainer unticked."
            : moving == 0 ? "Nothing stored on those retainers."
            : Slots.FreeInBags() == 0 ? "Free up at least one bag slot."
            : !plugin.CanStart ? "Open the retainer list at a summoning bell."
            : null;

        using (ImRaii.Disabled(problem is not null))
        {
            if (ImGui.Button("Move everything over"))
                plugin.Condense();
        }

        if (problem is not null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(problem);
        }

        if (emptying.Count == 0)
            return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextWrapped("Still on the retainers you're emptying, as of the last scan. Take listings, crystals, gil and worn gear off by hand.");
        foreach (var r in emptying)
        {
            var left = new List<string>();
            if (r.UsedSlots != 0)
                left.Add(r.UsedSlots < 0 ? "items not counted yet" : $"{r.UsedSlots} stored stacks");
            if (r.Listed is null)
                left.Add("sell list not checked");
            else if (r.Listed.Count > 0)
                left.Add($"{r.Listed.Count} market listings");
            if (r.Items.Any(i => i.ItemId < 20))
                left.Add("crystals");
            if (r.Gil > 0)
                left.Add($"{r.Gil:N0} gil");
            if (r.Wearing > 0)
                left.Add($"{r.Wearing} pieces of worn gear");

            if (left.Count == 0)
                ImGui.TextColored(ImGuiColors.HealerGreen, $"{r.Name}: empty");
            else
                ImGui.BulletText($"{r.Name}: {string.Join(", ", left)}");
        }
    }

    private void DrawRetainers()
    {
        ImGui.TextWrapped("The game only loads a retainer's items while you have them open, so each one shows what they had "
            + "at the last scan. Press Scan all retainers at a summoning bell to update them, or open one yourself.");
        ImGui.Spacing();

        foreach (var retainer in plugin.Scanner.Snapshots(Plugin.PlayerState.ContentId).Values)
        {
            var sellList = retainer.Listed is { } l ? $"{l.Count} listed" : "sell list not opened yet";
            ImGui.BulletText($"{retainer.Name}: {retainer.Items.Count} sellable items, {sellList}, updated {Ago(retainer.ScannedUtc)}");
        }

        foreach (var name in plugin.Scanner.Unscanned)
            ImGui.BulletText($"{name}: not scanned yet");
    }

    private void DrawSettings()
    {
        var config = plugin.Config;
        var p = config.Pricing;
        var changed = false;

        using (ImRaii.ItemWidth(220 * ImGuiHelpers.GlobalScale))
        {
            changed |= ImGui.SliderInt("Days of sales to use", ref p.HistoryDays, 3, 60);
            changed |= ImGui.SliderFloat("Days until a sale counts half", ref p.HalfLifeDays, 1, 30, "%.0f");
            changed |= ImGui.InputInt("Undercut by (gil)", ref p.Undercut);
            changed |= ImGui.SliderInt("Lowest price (% of typical sale)", ref p.MinPercent, 10, 100);
            changed |= ImGui.SliderInt("Highest price (% of typical sale)", ref p.MaxPercent, 100, 300);
            changed |= ImGui.SliderInt("Advise holding if cheaper stock lasts (days)", ref p.MaxWaitDays, 1, 14);
            changed |= ImGui.SliderInt("Check prices again after (minutes)", ref config.CacheMinutes, 10, 240);
        }

        changed |= ImGui.Checkbox("Keep checking prices while this window is closed", ref config.CheckInBackground);
        changed |= ImGui.Checkbox("Tell me in chat when I'm undercut", ref config.NotifyUndercut);
        changed |= ImGui.Checkbox("Open this window at the summoning bell", ref config.OpenAtBell);
        changed |= ImGui.Checkbox("Scan all retainers as soon as I use a summoning bell", ref config.ScanAtBell);
        changed |= ImGui.Checkbox("At a summoning bell, sell listings marked \"Sell to NPC\" to an NPC by itself", ref config.AutoVendorListed);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("When the retainer list opens, listings marked \"Sell to NPC\" are taken off the market and that retainer "
                + "sells them to an NPC. Other stacks of the same item in their inventory are sold too. Only uses market data "
                + "checked in the last two hours. Sales can't be undone. Turn on the scan above too, so it works from fresh listings.");
        using (ImRaii.ItemWidth(220 * ImGuiHelpers.GlobalScale))
            changed |= ImGui.InputInt("Smallest listing worth selling (gil, price x quantity)", ref config.MinListingTotal, 100, 1000);
        changed |= ImGui.Checkbox("Include the armoury chest", ref config.IncludeArmoury);
        ImGui.TextDisabled("After changing the days of sales, press Refresh prices.");

        if (ImGui.Button("Reset pricing settings"))
        {
            config.Pricing = new PricingOptions();
            changed = true;
        }

        if (!changed)
            return;

        // Ctrl+click lets sliders go out of range.
        p = config.Pricing;
        p.HistoryDays = Math.Clamp(p.HistoryDays, 1, 90);
        p.HalfLifeDays = Math.Clamp(p.HalfLifeDays, 0.5f, 90);
        p.Undercut = Math.Max(0, p.Undercut);
        p.MinPercent = Math.Clamp(p.MinPercent, 1, 100);
        p.MaxPercent = Math.Clamp(p.MaxPercent, 100, 1000);
        p.MaxWaitDays = Math.Clamp(p.MaxWaitDays, 1, 60);
        config.CacheMinutes = Math.Clamp(config.CacheMinutes, 10, 1440);
        config.MinListingTotal = Math.Clamp(config.MinListingTotal, 0, 100_000_000);
        config.Save();
    }

    private static void Cell(string text)
    {
        ImGui.TableNextColumn();
        ImGui.Text(text);
    }

    private static string Gil(long? amount) => amount is > 0 ? amount.Value.ToString("N0") : "-";

    private static string Ago(DateTime utc)
    {
        var age = DateTime.UtcNow - utc;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago"
            : age.TotalDays < 1 ? $"{age.TotalHours:0} h ago"
            : $"{age.TotalDays:0} days ago";
    }
}
