using System.Collections.Generic;
using System.Linq;

namespace RetainerPriceCheck;

/// <summary>Runs each half of a condense round through the summoning bell.</summary>
public sealed class CondenseSteps(BellDriver bell, InventoryScanner scanner, ulong character, IReadOnlySet<ulong> emptying) : ICondenseSteps
{
    private const Category Everything = Category.SellToNpc | Category.Sell | Category.Hold | Category.NoPrice | Category.NotMarketable;

    // What you were carrying at the start stays with you.
    private readonly HashSet<(uint, int)> alreadyUsed = Slots.Read(InventoryScanner.Bags).Select(s => (s.Container, s.Slot)).ToHashSet();

    public bool Ready => bell.CanStart;
    public bool Running => bell.Running;
    public bool LastOk => bell.LastOk;
    public int InBags => Slots.Read(InventoryScanner.Bags).Count(s => !alreadyUsed.Contains((s.Container, s.Slot)));

    public StackMover Collected { get; private set; } = new(new StoreDesk(new HashSet<(uint, int)>()));
    public StackMover Stored { get; private set; } = new(new StoreDesk(new HashSet<(uint, int)>()));

    public bool StartCollect()
    {
        var visit = scanner.Snapshots(character).Where(s => emptying.Contains(s.Key) && s.Value.UsedSlots != 0)
            .Select(s => s.Key).ToHashSet();
        Collected = new StackMover(new WithdrawDesk(Everything, 0, (_, _, _) => null));
        return visit.Count > 0 && bell.Start(new WithdrawJob(Collected), visit);
    }

    public bool StartStore()
    {
        var visit = scanner.Snapshots(character).Where(s => !emptying.Contains(s.Key) && s.Value.UsedSlots < RetainerSnapshot.Capacity)
            .Select(s => s.Key).ToHashSet();
        Stored = new StackMover(new StoreDesk(alreadyUsed));
        return visit.Count > 0 && bell.Start(new StoreJob(Stored), visit);
    }
}
