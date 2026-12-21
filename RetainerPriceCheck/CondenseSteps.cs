using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace RetainerPriceCheck;

/// <summary>Runs each half of a condense round through the summoning bell.</summary>
public sealed class CondenseSteps : ICondenseSteps
{
    private const Category Everything = Category.SellToNpc | Category.Sell | Category.Hold | Category.NoPrice | Category.NotMarketable;

    /// <summary>Withdrawn gear can land in the armoury chest instead of the bags.</summary>
    public static readonly InventoryType[] Carried = [.. InventoryScanner.Bags, .. InventoryScanner.Armoury];

    private readonly BellDriver bell;
    private readonly InventoryScanner scanner;
    private readonly ulong character;
    private readonly IReadOnlySet<ulong> emptying;

    // What you were carrying at the start, slot by slot. Those stay with you.
    private readonly Dictionary<(uint, int), Stack> start;

    public CondenseSteps(BellDriver bell, InventoryScanner scanner, ulong character, IReadOnlySet<ulong> emptying)
    {
        this.bell = bell;
        this.scanner = scanner;
        this.character = character;
        this.emptying = emptying;
        start = Slots.Read(Carried).ToDictionary(s => (s.Container, s.Slot));
        Plugin.Log.Information("Condense: carrying {Count} stacks at the start", start.Count);
    }

    public bool Ready => bell.CanStart;
    public bool Running => bell.Running;
    public bool LastOk => bell.LastOk;

    /// <summary>Stacks in slots that were empty at the start, so everything in them was picked up.</summary>
    public int InBags => PickedUp().Count;

    /// <summary>Items added onto stacks you were already carrying. They stay with you.</summary>
    public int Merged => Slots.Read(Carried)
        .Where(s => start.TryGetValue((s.Container, s.Slot), out var old) && old.ItemId == s.ItemId && s.Quantity > old.Quantity)
        .Sum(s => s.Quantity - start[(s.Container, s.Slot)].Quantity);

    public StackMover Collected { get; private set; } = new(new StoreDesk([], new HashSet<(uint, int)>()));
    public StackMover Stored { get; private set; } = new(new StoreDesk([], new HashSet<(uint, int)>()));

    public bool StartCollect()
    {
        var visit = scanner.Snapshots(character).Where(s => emptying.Contains(s.Key) && s.Value.UsedSlots != 0)
            .Select(s => s.Key).ToHashSet();
        Collected = new StackMover(new WithdrawDesk(Everything, 0, (_, _, _) => null));
        Plugin.Log.Information("Condense: collecting from {Count} retainers", visit.Count);
        return visit.Count > 0 && bell.Start(new WithdrawJob(Collected), visit);
    }

    public bool StartStore()
    {
        var visit = scanner.Snapshots(character).Where(s => !emptying.Contains(s.Key) && s.Value.UsedSlots < RetainerSnapshot.Capacity)
            .Select(s => s.Key).ToHashSet();
        Stored = new StackMover(new StoreDesk(Carried, start.Keys.ToHashSet()));
        Plugin.Log.Information("Condense: storing {Stacks} stacks on {Count} retainers ({Merged} items merged into your own stacks)",
            InBags, visit.Count, Merged);
        return visit.Count > 0 && bell.Start(new StoreJob(Stored), visit);
    }

    private List<Stack> PickedUp() => Slots.Read(Carried).Where(s => !start.ContainsKey((s.Container, s.Slot))).ToList();
}
