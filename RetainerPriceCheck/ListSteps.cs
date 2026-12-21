using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace RetainerPriceCheck;

/// <summary>Runs each listing step through the summoning bell.</summary>
public sealed class ListSteps : IRelistSteps
{
    private const int SellListSize = 20;

    private readonly BellDriver bell;
    private readonly InventoryScanner scanner;
    private readonly ulong character;
    private readonly IReadOnlyDictionary<(uint ItemId, bool Hq), long> prices;
    private readonly int maxQuantity;
    private readonly long minTotal;
    private readonly List<Lister> listers = [];

    // What you were carrying at the start. Those stay with you and are never listed.
    private readonly HashSet<(uint, int)> start;

    public ListSteps(BellDriver bell, InventoryScanner scanner, ulong character,
        IReadOnlyDictionary<(uint ItemId, bool Hq), long> prices, int maxQuantity, long minTotal)
    {
        this.bell = bell;
        this.scanner = scanner;
        this.character = character;
        this.prices = prices;
        this.maxQuantity = maxQuantity;
        this.minTotal = minTotal;
        start = Slots.Read(InventoryScanner.Bags).Select(s => (s.Container, s.Slot)).ToHashSet();
    }

    public bool Ready => bell.CanStart;
    public bool Running => bell.Running;
    public bool LastOk => bell.LastOk;
    public int Listed => listers.Sum(l => l.Listed);
    public int FreeBagSlots => Slots.FreeInBags();

    public int Leftover => Retainers().Where(IsFull).Sum(r => r.Items.Count(i => Eligible(i.ItemId, i.Hq, i.Quantity)));

    public int FreeListings => Retainers().Where(r => r.Listed is not null).Sum(r => Math.Max(0, SellListSize - r.Listed!.Count));

    public int InBags => Carried().Count;

    public bool StartListOwn()
    {
        var visit = Ids(r => !IsFull(r) && r.Items.Any(i => Eligible(i.ItemId, i.Hq, i.Quantity)));
        return visit.Count > 0 && Start(new SellDesk(InventoryScanner.RetainerPages), false, visit);
    }

    public bool StartCollect()
    {
        var visit = Ids(r => IsFull(r) && r.Items.Any(i => Eligible(i.ItemId, i.Hq, i.Quantity)));
        var room = Math.Min(FreeListings, FreeBagSlots);
        Plugin.Log.Information("Listing: taking up to {Room} stacks off {Count} full retainers", room, visit.Count);
        var mover = new StackMover(new TakeForListingDesk(Eligible, prices, maxQuantity, room));
        return visit.Count > 0 && room > 0 && bell.Start(new WithdrawJob(mover), visit);
    }

    public bool StartListBags()
    {
        var visit = Ids(r => !IsFull(r));
        Plugin.Log.Information("Listing: {Stacks} stacks from your bags on {Count} retainers", InBags, visit.Count);
        return visit.Count > 0 && Start(new SellDesk(InventoryScanner.Bags, s => !start.Contains((s.Container, s.Slot))), true, visit);
    }

    private bool Start(SellDesk desk, bool fromBags, HashSet<ulong> visit)
    {
        var lister = new Lister(desk, prices, maxQuantity, minTotal);
        if (!bell.Start(new ListJob(lister, fromBags), visit))
            return false;
        listers.Add(lister);
        return true;
    }

    private bool Eligible(uint itemId, bool hq, int quantity)
        => prices.TryGetValue((itemId, hq), out var price) && price * Math.Min(quantity, maxQuantity) >= minTotal;

    private static bool IsFull(RetainerSnapshot r) => r.Listed is { Count: >= SellListSize };

    private IEnumerable<RetainerSnapshot> Retainers() => scanner.Snapshots(character).Values;

    private HashSet<ulong> Ids(Func<RetainerSnapshot, bool> keep)
        => scanner.Snapshots(character).Where(s => keep(s.Value)).Select(s => s.Key).ToHashSet();

    private List<Stack> Carried()
        => Slots.Read(InventoryScanner.Bags).Where(s => !start.Contains((s.Container, s.Slot)) && Eligible(s.ItemId, s.Hq, s.Quantity)).ToList();
}

/// <summary>Takes ticked items off a retainer, most valuable first, no more than there is room to list.</summary>
public sealed class TakeForListingDesk(Func<uint, bool, int, bool> eligible,
    IReadOnlyDictionary<(uint ItemId, bool Hq), long> prices, int maxQuantity, int limit) : IMoveDesk
{
    private int taken;

    public bool HasRoom => taken < limit && Slots.FreeInBags() > 0;

    public Stack? Next(IReadOnlySet<Stack> except)
        => Slots.Read(InventoryScanner.RetainerPages)
            .Where(s => !except.Contains(s) && eligible(s.ItemId, s.Hq, s.Quantity))
            .OrderByDescending(s => prices[(s.ItemId, s.Hq)] * Math.Min(s.Quantity, maxQuantity))
            .Cast<Stack?>()
            .FirstOrDefault();

    public Stack? Look(Stack stack) => Slots.Look(stack.Container, stack.Slot);

    public bool Move(Stack stack) => Slots.Send(stack, 0);

    public void Done(Stack stack) => taken++;
}
