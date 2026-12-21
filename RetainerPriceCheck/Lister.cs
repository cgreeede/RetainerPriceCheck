using System;
using System.Collections.Generic;
using System.Linq;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>One stack in a bag or retainer page.</summary>
public readonly record struct Stack(uint Container, int Slot, uint ItemId, bool Hq, int Quantity);

/// <summary>The parts of the game that listing an item needs.</summary>
public interface ISellDesk
{
    int FreeListings { get; }
    bool DialogOpen { get; }
    (long Price, int Quantity) DialogValues { get; }
    IEnumerable<Stack> Stacks();
    bool DialogIsFor(Stack stack);
    void OpenDialog(Stack stack);
    void Fill(long price, int quantity);
    void Confirm();
    void CloseDialog();
    int CountListed(uint itemId, bool hq, int quantity, long price);
}

/// <summary>
/// Lists approved items at approved prices on the open retainer. The price is read back before
/// confirming and the finished listing is checked after. Listings worth less than minTotal are skipped. Any mismatch stops everything.
/// </summary>
public sealed class Lister(ISellDesk desk, IReadOnlyDictionary<(uint ItemId, bool Hq), long> prices, int maxQuantity, long minTotal = 0)
{
    public const long MaxPrice = 999_999_999;

    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(5);

    private enum State { Idle, Opening, Filled, Confirming }

    private readonly HashSet<Stack> refused = [];
    private State state;
    private Stack current;
    private long price;
    private int quantity;
    private int listedBefore;
    private int refusedInARow;
    private DateTime stateAt;
    private DateTime? startedAt;
    private DateTime? finishedAt;

    public int Listed { get; private set; }
    public long Value { get; private set; }
    public int Refused { get; private set; }

    /// <summary>Set when something didn't match. Nothing more happens after that.</summary>
    public string? Fault { get; private set; }

    /// <summary>True when none of the approved items are left to list.</summary>
    public bool NothingLeft { get; private set; }

    public void NextRetainer()
    {
        refused.Clear();
        state = State.Idle;
        startedAt = null;
        finishedAt = null;
    }

    /// <summary>Call every frame while the sell list is open. Returns true when done with this retainer.</summary>
    public bool Tick(DateTime now)
    {
        if (Fault is not null)
            return false;

        startedAt ??= now;
        if (now - startedAt < Settle)
            return false;

        switch (state)
        {
            case State.Idle:
                return Idle(now);

            case State.Opening:
                if (desk.DialogOpen)
                {
                    if (!desk.DialogIsFor(current))
                    {
                        Fault = "The sale window opened for a different item.";
                        return false;
                    }

                    if (now - stateAt < Between)
                        return false;
                    desk.Fill(price, quantity);
                    Enter(State.Filled, now);
                }
                else if (now - stateAt > GiveUp)
                {
                    // The game won't sell it, for example because it's damaged.
                    refused.Add(current);
                    Refused++;
                    if (++refusedInARow >= 3)
                        Fault = "The sale window didn't open for several items in a row.";
                    Enter(State.Idle, now);
                }

                return false;

            case State.Filled:
                if (!desk.DialogOpen)
                    Fault = "The sale window closed before the item was listed.";
                else if (now - stateAt < Between)
                    return false;
                else if (!desk.DialogIsFor(current) || desk.DialogValues != (price, quantity))
                    Fault = "The sale window didn't show the right item, price and quantity, so nothing was confirmed.";
                else
                {
                    listedBefore = desk.CountListed(current.ItemId, current.Hq, quantity, price);
                    desk.Confirm();
                    Enter(State.Confirming, now);
                }

                return false;

            default:
                if (desk.CountListed(current.ItemId, current.Hq, quantity, price) > listedBefore)
                {
                    if (desk.DialogOpen)
                        desk.CloseDialog();
                    Listed++;
                    Value += price * quantity;
                    refusedInARow = 0;
                    Enter(State.Idle, now);
                }
                else if (now - stateAt > GiveUp)
                {
                    Fault = $"Couldn't confirm a listing of {quantity} at {price:N0} each. Check this retainer's sell list.";
                }

                return false;
        }
    }

    private bool Idle(DateTime now)
    {
        // Stays open briefly so the scanner records the new listings.
        if (finishedAt is { } finished)
            return now - finished > Settle + Settle;

        if (now - stateAt < Between || desk.DialogOpen)
            return false;

        var best = desk.Stacks()
            .Where(s => !refused.Contains(s) && prices.TryGetValue((s.ItemId, s.Hq), out var p) && p is > 0 and <= MaxPrice
                && p * Math.Min(s.Quantity, maxQuantity) >= minTotal)
            .OrderByDescending(s => prices[(s.ItemId, s.Hq)] * Math.Min(s.Quantity, maxQuantity))
            .Cast<Stack?>()
            .FirstOrDefault();

        NothingLeft = best is null;
        if (best is not { } next || desk.FreeListings <= 0)
        {
            finishedAt = now;
            return false;
        }

        current = next;
        price = prices[(next.ItemId, next.Hq)];
        quantity = Math.Min(next.Quantity, maxQuantity);
        desk.OpenDialog(next);
        Enter(State.Opening, now);
        return false;
    }

    private void Enter(State next, DateTime now)
    {
        state = next;
        stateAt = now;
    }
}
