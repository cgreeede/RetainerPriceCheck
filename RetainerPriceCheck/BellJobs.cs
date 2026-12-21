using System;

namespace RetainerPriceCheck;

/// <summary>Something to do at each retainer.</summary>
public interface IBellJob
{
    /// <summary>Row in the game's Addon text sheet for the retainer menu entry to open.</summary>
    uint MenuText { get; }

    /// <summary>Windows that belong to that entry.</summary>
    string[] Windows { get; }

    string Verb { get; }

    /// <summary>Changes whenever something gets done, which restarts the time limit.</summary>
    int Progress { get; }

    /// <summary>No point visiting more retainers.</summary>
    bool EndEarly { get; }

    /// <summary>A reason to stop right now with the windows left as they are.</summary>
    string? Fault { get; }

    /// <summary>This job sells to NPCs, so leaving a retainer brings up the buyback reminder.</summary>
    bool LeavesBuyback => false;

    void NextRetainer();

    /// <summary>Called every frame while the window is open. Returns true when done with this retainer.</summary>
    bool Tick(DateTime now);

    /// <param name="problem">Why it stopped, or null if it ran to the end.</param>
    string Report(string? problem, int visited);
}

public sealed class ScanJob(InventoryScanner scanner) : IBellJob
{
    public uint MenuText => 2380; // Sell items in your inventory on the market.
    public string[] Windows => ["RetainerSellList"];
    public string Verb => "Scanning";
    public int Progress => 0;
    public bool EndEarly => false;
    public string? Fault => null;

    public void NextRetainer() => scanner.SellListScanned = false;

    public bool Tick(DateTime now) => scanner.SellListScanned;

    public string Report(string? problem, int visited) => problem ?? $"Scanned {visited} retainers.";
}

public sealed class WithdrawJob(StackMover mover) : IBellJob
{
    public uint MenuText => 2378; // Entrust or withdraw items.
    public string[] Windows => ["InventoryRetainer", "InventoryRetainerLarge"];
    public string Verb => "Withdrawing from";
    public int Progress => mover.Moved + mover.Refused;
    public bool EndEarly => mover.Full || mover.Broken;
    public string? Fault => null;

    public void NextRetainer() => mover.NextRetainer();

    public bool Tick(DateTime now) => mover.Tick(now);

    public string Report(string? problem, int visited)
    {
        var text = $"Withdrew {mover.Moved} stacks.";
        if (problem is not null)
            text += $" {problem}";
        else if (mover.Broken)
            text += " Stopped because several in a row wouldn't move.";
        else if (mover.Full)
            text += " Your bags are full.";
        if (mover.Refused > 0)
            text += $" {mover.Refused} couldn't be taken, often because you already carry a unique item.";
        return text;
    }
}

public sealed class StoreJob(StackMover mover) : IBellJob
{
    public uint MenuText => 2378; // Entrust or withdraw items.
    public string[] Windows => ["InventoryRetainer", "InventoryRetainerLarge"];
    public string Verb => "Storing on";
    public int Progress => mover.Moved + mover.Refused;

    // A full retainer only means trying the next one.
    public bool EndEarly => mover.NothingLeft || mover.Broken;
    public string? Fault => null;

    public void NextRetainer() => mover.NextRetainer();

    public bool Tick(DateTime now) => mover.Tick(now);

    public string Report(string? problem, int visited) => $"Stored {mover.Moved} stacks. {problem}".TrimEnd();
}

public sealed class ListJob(Lister lister, bool fromBags) : IBellJob
{
    // Sell items in your inventory, or in your retainer's inventory, on the market.
    public uint MenuText => fromBags ? 2380u : 2381u;
    public string[] Windows => ["RetainerSellList", "RetainerSell"];
    public string Verb => "Listing on";
    public int Progress => lister.Listed + lister.Refused;

    // Bags are shared, so once they're done so is the job. Each retainer's own items are separate.
    public bool EndEarly => fromBags && lister.NothingLeft;
    public string? Fault => lister.Fault;

    public void NextRetainer() => lister.NextRetainer();

    public bool Tick(DateTime now) => lister.Tick(now);

    public string Report(string? problem, int visited)
    {
        var text = $"Listed {lister.Listed} stacks for {lister.Value:N0} gil.";
        if (problem is not null)
            text += $" {problem}";
        else if (fromBags && !lister.NothingLeft)
            text += " Your retainers' sell lists are full.";
        if (lister.Refused > 0)
            text += $" {lister.Refused} couldn't be put up for sale.";
        return text;
    }
}

public sealed class RepriceJob(Repricer repricer) : IBellJob
{
    public uint MenuText => 2380; // Sell items in your inventory on the market.
    public string[] Windows => ["RetainerSellList", "RetainerSell"];
    public string Verb => "Updating prices on";
    public int Progress => repricer.Changed + repricer.Removed + repricer.Refused;
    public bool EndEarly => false;
    public string? Fault => repricer.Fault;

    public void NextRetainer() => repricer.NextRetainer();

    public bool Tick(DateTime now) => repricer.Tick(now);

    public string Report(string? problem, int visited)
    {
        var text = $"Updated {repricer.Changed} prices and took {repricer.Removed} listings off the market. {problem}".TrimEnd();
        if (repricer.Refused > 0)
            text += $" {repricer.Refused} couldn't be changed. If any were being taken off, that retainer's inventory may be full.";
        return text;
    }
}

public sealed class NpcJob(StackMover mover, NpcDesk desk, bool onlyBags) : IBellJob
{
    public uint MenuText => 2378; // Entrust or withdraw items.
    public string[] Windows => ["InventoryRetainer", "InventoryRetainerLarge"];
    public string Verb => "Selling to an NPC through";
    public int Progress => mover.Moved + mover.Refused;
    public bool EndEarly => mover.Broken || (onlyBags && mover.NothingLeft);
    public string? Fault => null;
    public bool LeavesBuyback => true;

    public void NextRetainer() => mover.NextRetainer();

    public bool Tick(DateTime now) => mover.Tick(now);

    public string Report(string? problem, int visited)
    {
        var text = $"Sold {mover.Moved} stacks to an NPC for about {desk.Gil:N0} gil.";
        if (problem is not null)
            text += $" {problem}";
        else if (mover.Broken)
            text += " Stopped because several in a row wouldn't sell.";
        if (mover.Refused > 0)
            text += $" Skipped {mover.Refused} the game wouldn't sell without a confirmation.";
        return text;
    }
}
