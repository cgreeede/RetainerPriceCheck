using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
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
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    public const string BagsName = "My bags";
    private const string Command = "/rprice";

    private readonly WindowSystem windows = new("RetainerPriceCheck");
    private readonly MainWindow window;
    private DateTime nextScan;

    public Configuration Config { get; }
    public InventoryScanner Scanner { get; }
    public MarketCache Market { get; }
    public List<Row> ToSell { get; private set; } = [];
    public List<Row> Listed { get; private set; } = [];

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Scanner = new InventoryScanner(Config);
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

    private void OnUpdate(IFramework framework)
    {
        if (DateTime.UtcNow < nextScan)
            return;
        nextScan = DateTime.UtcNow.AddSeconds(1);

        if (!PlayerState.IsLoaded || PlayerState.ContentId == 0)
        {
            ToSell = [];
            Listed = [];
            return;
        }

        // Retainers are scanned even with the window closed; the rest only matters while it's open.
        if (Scanner.ScanRetainer(PlayerState.ContentId))
            Config.Save();

        if (!window.IsOpen)
            return;

        Scanner.ScanBags();
        BuildRows();
        RefreshPrices(false);
    }

    private void BuildRows()
    {
        var retainers = Scanner.Snapshots(PlayerState.ContentId).Values;
        var mine = retainers.Select(r => r.Name).ToHashSet();
        var now = DateTimeOffset.UtcNow;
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
            // NPCs pay 10% more for HQ, rounded up.
            var vendor = stored.Hq ? (long)Math.Ceiling(item.PriceLow * 1.1) : item.PriceLow;
            var market = Market.Get(stored.ItemId);
            var suggestion = market is null
                ? null
                : Pricing.Suggest(market, stored.Hq, stored.Quantity, vendor, mine, Config.Pricing, now);
            return new Row(stored.ItemId, item.Name.ToString(), item.Icon, stored.Hq, stored.Quantity, location,
                stored.Price, market, suggestion);
        }
    }
}
