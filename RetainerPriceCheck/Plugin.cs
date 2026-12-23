using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <param name="MyPrice">Your current asking price, or 0 if the item isn't listed.</param>
public sealed record Row(
    uint ItemId, string Name, ushort Icon, bool Hq, int Quantity, string Location, long MyPrice,
    MarketData? Market, Suggestion? Suggestion);

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    public const string BagsName = "My bags";
    private const string Command = "/rprice";

    private readonly WindowSystem windows = new("RetainerPriceCheck");
    private readonly MainWindow window;
    private DateTime nextScan;
    private DateTime nextBackgroundScan;
    private DateTime nextBackgroundFetch;
    private bool atBell;
    private HashSet<string> myRetainers = [];
    private Condenser? condenser;
    private Relister? relister;
    private JobChain? chain;
    private bool announceChain;
    private Repricer? autoRepricer;
    private Dictionary<(uint ItemId, bool Hq), long> autoVendor = [];
    private Discarder? discarder;
    private bool discardReported;

    // Listings already announced, so each one is only mentioned once per asking price.
    private readonly HashSet<(string, uint, bool, long)> announced = [];

    public Configuration Config { get; }
    public InventoryScanner Scanner { get; }
    public BellDriver Bell { get; }
    public MarketCache Market { get; }
    public List<Row> ToSell { get; private set; } = [];
    public List<Row> Listed { get; private set; } = [];

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Scanner = new InventoryScanner(Config);
        Bell = new BellDriver();
        Market = new MarketCache(Config);
        window = new MainWindow(this);
        windows.AddWindow(window);

        Commands.AddHandler(Command, new CommandInfo((_, _) => window.Toggle())
        {
            HelpMessage = "Open the retainer price list.",
        });

        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += window.OpenSettings;
        Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Framework.Update -= OnUpdate;
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= window.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= window.OpenSettings;
        Commands.RemoveHandler(Command);
        windows.RemoveAllWindows();
        Market.Dispose();
    }

    public void RefreshPrices(bool force)
        => Market.Refresh(PlayerState.HomeWorld.RowId, ToSell.Concat(Listed).Select(r => r.ItemId), force);

    /// <summary>Starts withdrawing the chosen categories from every retainer that has some.</summary>
    public void Withdraw()
    {
        condenser = null;
        relister = null;
        chain = null;
        discarder = null;
        var wanted = Config.Withdraw;
        HashSet<ulong>? visit = null;

        // Items that can't go on the market aren't in the snapshots, so finding them means checking everyone.
        if (!wanted.HasFlag(Category.NotMarketable))
        {
            var names = Withdrawable.Where(r => wanted.HasFlag(Categories.Of(r.Suggestion))).Select(r => r.Location).ToHashSet();
            visit = Scanner.Snapshots(PlayerState.ContentId).Where(s => names.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();
        }

        Bell.Start(new WithdrawJob(new StackMover(new WithdrawDesk(wanted, Config.KeepFreeSlots, SuggestFor))), visit);
    }

    public bool Working => Bell.Running || condenser is { Result: null } || relister is { Result: null } || chain is { Result: null } || discarder is { Finished: false, Fault: null };
    public bool CanStart => !Working && Bell.CanStart;

    /// <summary>What to show about the current or last job.</summary>
    public string? Status => discarder is { } d
        ? d.Finished || d.Fault is not null ? d.Report() : $"Discarding {d.Discarded + d.Skipped + 1} of {d.Count}..."
        : chain is { } c
        ? c.Result ?? Bell.Status
        : relister is { } r
        ? r.Result ?? $"{r.Doing} {Bell.Status}"
        : condenser switch
    {
        { Result: { } result } => result,
        not null => $"Condensing, {condenser.Moved} stacks stored. {Bell.Status}",
        _ => Bell.Status,
    };

    public void ScanAll()
    {
        condenser = null;
        relister = null;
        chain = null;
        discarder = null;
        Bell.Start(new ScanJob(Scanner));
    }

    /// <summary>Moves everything stored on the chosen retainers onto the others.</summary>
    public void Condense()
    {
        discarder = null;
        if (CanStart)
            condenser = new Condenser(new CondenseSteps(Bell, Scanner, PlayerState.ContentId, Config.Emptying.ToHashSet()), DateTime.UtcNow);
    }

    public void Cancel()
    {
        condenser?.Cancel();
        relister?.Cancel();
        chain?.Cancel();
        discarder?.Cancel();
        Bell.Cancel();
    }

    /// <summary>Puts approved items up for sale at exactly the approved prices.</summary>
    public void ListForSale(IReadOnlyDictionary<(uint ItemId, bool Hq), long> prices)
    {
        condenser = null;
        relister = null;
        chain = null;
        discarder = null;
        var fromBags = Config.ListFromBags;
        if (!fromBags)
        {
            // From retainers, extras on full sell lists get carried to retainers with room.
            if (CanStart)
                relister = new Relister(new ListSteps(Bell, Scanner, PlayerState.ContentId, prices,
                    Config.MaxListingQuantity, Config.MinListingTotal), DateTime.UtcNow);
            return;
        }

        var holders = ToSell.Where(r => prices.ContainsKey((r.ItemId, r.Hq))).Select(r => r.Location).ToHashSet();
        var visit = Scanner.Snapshots(PlayerState.ContentId)
            .Where(s => (s.Value.Listed?.Count ?? 0) < 20 && (fromBags || holders.Contains(s.Value.Name)))
            .Select(s => s.Key).ToHashSet();

        var desk = new SellDesk(fromBags ? InventoryScanner.Bags : InventoryScanner.RetainerPages);
        Bell.Start(new ListJob(new Lister(desk, prices, Config.MaxListingQuantity, Config.MinListingTotal), fromBags), visit);
    }

    /// <summary>Why discarding can't start right now, or null if it can. The game refuses while you're busy.</summary>
    public string? DiscardBlocked()
    {
        if (Working)
            return "Already busy.";
        if (Condition[ConditionFlag.OccupiedSummoningBell])
            return "Step away from the summoning bell first. The game won't discard while you're using it.";
        if (Condition[ConditionFlag.InCombat])
            return "Not while in combat.";
        ConditionFlag[] busy =
        [
            ConditionFlag.Occupied, ConditionFlag.Occupied30, ConditionFlag.Occupied33, ConditionFlag.Occupied38,
            ConditionFlag.Occupied39, ConditionFlag.OccupiedInEvent, ConditionFlag.OccupiedInQuestEvent,
            ConditionFlag.OccupiedInCutSceneEvent, ConditionFlag.WatchingCutscene, ConditionFlag.WatchingCutscene78,
            ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.Crafting, ConditionFlag.PreparingToCraft,
            ConditionFlag.ExecutingCraftingAction, ConditionFlag.Gathering, ConditionFlag.Mounted, ConditionFlag.BoundByDuty,
        ];
        return busy.Any(f => Condition[f]) ? "Not while busy. Close other windows, dismount, and leave any duty first." : null;
    }

    /// <summary>Discards exactly the approved stacks from your bags and armoury. Doesn't need a bell.</summary>
    public void Discard(IReadOnlyList<Stack> approved)
    {
        if (DiscardBlocked() is not null || approved.Count == 0)
            return;
        condenser = null;
        relister = null;
        chain = null;
        discarder = new Discarder(new DiscardDesk(), approved);
        discardReported = false;
        Log.Information("Discard: starting with {Count} stacks", approved.Count);
    }

    /// <summary>Has retainers sell approved items to an NPC.</summary>
    public void SellToNpc(IReadOnlyDictionary<(uint ItemId, bool Hq), long> approved)
    {
        condenser = null;
        relister = null;
        chain = null;
        discarder = null;
        var snapshots = Scanner.Snapshots(PlayerState.ContentId);
        var holders = ToSell.Where(r => approved.ContainsKey((r.ItemId, r.Hq))).Select(r => r.Location).ToHashSet();
        var visit = snapshots.Where(s => Config.NpcFromRetainers && holders.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();

        // Any retainer can sell what's in your bags, so the first one visited does it.
        var onlyBags = visit.Count == 0;
        if (onlyBags)
            visit = snapshots.Keys.ToHashSet();

        InventoryType[] source = [.. Config.NpcFromBags ? InventoryScanner.Bags : [], .. Config.NpcFromRetainers ? InventoryScanner.RetainerPages : []];
        var desk = new NpcDesk(source, approved);
        Bell.Start(new NpcJob(new StackMover(desk), desk, onlyBags), visit);
    }

    /// <summary>NPC price per unit, or 0 if it can't be sold to one.</summary>
    public static long NpcPrice(uint itemId, bool hq)
        => DataManager.GetExcelSheet<Item>().TryGetRow(itemId, out var item) ? VendorPrice(item, hq) : 0;

    /// <summary>Changes approved listings to exactly the approved prices.</summary>
    /// <summary>A new price that means: take the listing off and have the retainer sell it to an NPC.</summary>
    public const long SellToVendor = -1;

    /// <param name="targets">New price per listing. 0 takes it off the market, <see cref="SellToVendor"/> also sells it to an NPC.</param>
    public void UpdatePrices(IReadOnlyDictionary<(uint ItemId, bool Hq, long OldPrice, int Quantity), long> targets)
    {
        condenser = null;
        relister = null;
        chain = null;
        discarder = null;
        var holders = Listed.Where(r => targets.ContainsKey((r.ItemId, r.Hq, r.MyPrice, r.Quantity))).Select(r => r.Location).ToHashSet();
        var visit = Scanner.Snapshots(PlayerState.ContentId).Where(s => holders.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();
        var vendor = targets.Where(t => t.Value == SellToVendor).Select(t => (t.Key.ItemId, t.Key.Hq)).Distinct()
            .ToDictionary(k => k, k => NpcPrice(k.ItemId, k.Hq));
        var repricer = new Repricer(new RepriceDesk(), targets.ToDictionary(t => t.Key, t => Math.Max(0, t.Value)));
        if (vendor.Count == 0)
        {
            Bell.Start(new RepriceJob(repricer), visit);
            return;
        }

        // Only retainers that held a listing to sell are visited for the NPC sale.
        var sellers = Listed.Where(r => targets.TryGetValue((r.ItemId, r.Hq, r.MyPrice, r.Quantity), out var v) && v == SellToVendor)
            .Select(r => r.Location).ToHashSet();
        var sellVisit = Scanner.Snapshots(PlayerState.ContentId).Where(s => sellers.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();
        var desk = new NpcDesk(InventoryScanner.RetainerPages, vendor);
        chain = new JobChain(Bell,
        [
            () => Bell.Start(new RepriceJob(repricer), visit),
            () => Bell.Start(new NpcJob(new StackMover(desk), desk, false), sellVisit),
        ], DateTime.UtcNow);
    }

    /// <summary>Priced items on retainers. Crystals don't use bag slots and need a quantity, so they stay put.</summary>
    public IEnumerable<Row> Withdrawable => ToSell.Where(r => r.Location != BagsName && r.ItemId >= 20);

    private Suggestion? SuggestFor(uint itemId, bool hq, int quantity)
        => Market.Get(itemId) is { } market && DataManager.GetExcelSheet<Item>().TryGetRow(itemId, out var item)
            ? Pricing.Suggest(market, hq, quantity, VendorPrice(item, hq), myRetainers, Config.Pricing, DateTimeOffset.UtcNow)
            : null;

    // NPCs pay 10% more for HQ, rounded up.
    public static long VendorPrice(Item item, bool hq)
        => hq ? (long)Math.Ceiling(item.PriceLow * 1.1) : item.PriceLow;

    private void OnUpdate(IFramework framework)
    {
        Bell.Tick();
        condenser?.Tick(DateTime.UtcNow);
        relister?.Tick(DateTime.UtcNow);
        chain?.Tick(DateTime.UtcNow);
        if (announceChain && chain?.Result is { } chainResult)
        {
            announceChain = false;
            if (chainResult != "Nothing needed doing.")
                Chat.Print(chainResult, "Price Check");
        }
        if (discarder is { } d)
        {
            d.Tick(DateTime.UtcNow);
            if (!discardReported && (d.Finished || d.Fault is not null))
            {
                discardReported = true;
                Log.Information("Discard: {Report}", d.Report());
                if (d.Fault is null)
                    Chat.Print(d.Report(), "Price Check");
                else
                    Chat.PrintError(d.Report(), "Price Check");
            }
        }

        if (DateTime.UtcNow < nextScan)
            return;
        nextScan = DateTime.UtcNow.AddSeconds(Working ? 0.5 : 1);

        if (!PlayerState.IsLoaded || PlayerState.ContentId == 0)
        {
            ToSell = [];
            Listed = [];
            announced.Clear();
            return;
        }

        // Retainers are scanned even with the window closed; the rest only matters while it's open.
        if (Scanner.ScanRetainer(PlayerState.ContentId))
            Config.Save();

        // The retainer list closes and reopens around each retainer, so this only counts once per bell visit.
        if (!Condition[ConditionFlag.OccupiedSummoningBell])
        {
            atBell = false;
        }
        else if (!atBell && InventoryScanner.IsOpen("RetainerList"))
        {
            atBell = true;
            if (Config.OpenAtBell)
                window.IsOpen = true;
            StartAtBell();
        }

        if (!window.IsOpen)
        {
            if (!Config.CheckInBackground || DateTime.UtcNow < nextBackgroundScan)
                return;
            nextBackgroundScan = DateTime.UtcNow.AddSeconds(10);
        }

        Scanner.ScanBags();
        BuildRows();

        // With the window closed, new items wait a few minutes so looting doesn't send a request each time.
        if (window.IsOpen || DateTime.UtcNow >= nextBackgroundFetch)
        {
            nextBackgroundFetch = DateTime.UtcNow.AddMinutes(5);
            RefreshPrices(false);
        }

        if (Config.NotifyUndercut && !Market.Busy)
            AnnounceUndercuts();
    }

    private void AnnounceUndercuts()
    {
        var undercut = Listed
            .Where(r => r.Suggestion is { } s && Pricing.IsUndercut(r.MyPrice, s)
                && announced.Add((r.Location, r.ItemId, r.Hq, r.MyPrice)))
            .ToList();

        foreach (var row in undercut.Take(5))
        {
            Chat.Print($"{row.Name}{(row.Hq ? " (HQ)" : "")} on {row.Location} was undercut. Yours: {row.MyPrice:N0}, "
                + $"lowest: {row.Suggestion!.Lowest:N0}, suggested: {row.Suggestion.Price:N0}.", "Price Check");
        }

        if (undercut.Count > 5)
            Chat.Print($"{undercut.Count - 5} more listings were undercut. Type {Command} to see them.", "Price Check");
    }

    /// <summary>What runs by itself when the retainer list opens, as chosen in Settings.</summary>
    private void StartAtBell()
    {
        if (Working)
            return;

        var steps = new List<Func<bool>>();
        if (Config.ScanAtBell)
            steps.Add(() => Bell.Start(new ScanJob(Scanner)));
        if (Config.AutoVendorListed)
        {
            steps.Add(StartAutoVendorRemoval);
            steps.Add(StartAutoVendorSale);
        }

        if (steps.Count == 0)
            return;

        condenser = null;
        relister = null;
        discarder = null;
        chain = new JobChain(Bell, steps, DateTime.UtcNow);
        announceChain = Config.AutoVendorListed;
    }

    /// <summary>Takes listings marked "Sell to NPC" off the market. Decided now, from the freshest scan.</summary>
    private bool StartAutoVendorRemoval()
    {
        autoRepricer = null;
        autoVendor = [];
        Scanner.ScanBags();
        BuildRows();

        // Only on fresh market data, since nobody checks the list first.
        var now = DateTimeOffset.UtcNow;
        var picks = Listed.Where(r => r is { MyPrice: > 0, Suggestion.Advice: Advice.Vendor, Market: { } m }
                && m.FetchedAt > now.AddHours(-2) && NpcPrice(r.ItemId, r.Hq) > 0)
            .ToList();
        if (picks.Count == 0)
        {
            Log.Information("Auto NPC sale: nothing listed is marked Sell to NPC");
            return false;
        }

        var targets = picks.GroupBy(r => (r.ItemId, r.Hq, r.MyPrice, r.Quantity)).ToDictionary(g => g.Key, _ => 0L);
        autoVendor = picks.Select(r => (r.ItemId, r.Hq)).Distinct().ToDictionary(k => k, k => NpcPrice(k.ItemId, k.Hq));
        var names = picks.Select(r => r.Location).ToHashSet();
        var visit = Scanner.Snapshots(PlayerState.ContentId).Where(s => names.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();
        Log.Information("Auto NPC sale: taking {Count} listings off the market", targets.Count);
        autoRepricer = new Repricer(new RepriceDesk(), targets);
        return Bell.Start(new RepriceJob(autoRepricer), visit);
    }

    /// <summary>Sells what was just taken off, on the same retainers. Skipped if nothing came off.</summary>
    private bool StartAutoVendorSale()
    {
        if (autoRepricer is not { Removed: > 0 } || autoVendor.Count == 0)
            return false;

        var names = Listed.Where(r => autoVendor.ContainsKey((r.ItemId, r.Hq))).Select(r => r.Location).ToHashSet();
        var visit = Scanner.Snapshots(PlayerState.ContentId).Where(s => names.Contains(s.Value.Name)).Select(s => s.Key).ToHashSet();
        var desk = new NpcDesk(InventoryScanner.RetainerPages, autoVendor);
        return Bell.Start(new NpcJob(new StackMover(desk), desk, false), visit);
    }

    private void BuildRows()
    {
        var retainers = Scanner.Snapshots(PlayerState.ContentId).Values;
        myRetainers = retainers.Select(r => r.Name).ToHashSet();
        var sheet = DataManager.GetExcelSheet<Item>();

        var toSell = Scanner.BagItems.Select(i => Build(i, BagsName)).ToList();
        var listed = new List<Row>();
        foreach (var retainer in retainers)
        {
            toSell.AddRange(retainer.Items.Select(i => Build(i, retainer.Name)));
            listed.AddRange((retainer.Listed ?? []).Select(i => Build(i, retainer.Name)));
        }

        ToSell = toSell;
        Listed = listed;

        Row Build(StoredItem stored, string location)
        {
            var item = sheet.GetRow(stored.ItemId);
            var market = Market.Get(stored.ItemId);
            var suggestion = SuggestFor(stored.ItemId, stored.Hq, stored.Quantity);
            return new Row(stored.ItemId, item.Name.ToString(), item.Icon, stored.Hq, stored.Quantity, location,
                stored.Price, market, suggestion);
        }
    }
}
