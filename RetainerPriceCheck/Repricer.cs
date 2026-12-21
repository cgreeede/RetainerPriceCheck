using System;
using System.Collections.Generic;
using System.Linq;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>One of your listings on the open retainer.</summary>
/// <param name="Row">Position in the sell list window.</param>
/// <param name="Slot">Slot in the retainer's market container, which stays the same when the list reorders.</param>
public readonly record struct MarketEntry(int Row, int Slot, uint ItemId, bool Hq, int Quantity, long Price);

/// <summary>The parts of the game that changing a price needs.</summary>
public interface IRepriceDesk
{
    IEnumerable<MarketEntry> Entries();
    bool MenuOpen { get; }
    void OpenMenu(MarketEntry entry);

    /// <summary>Returns false if the menu has no "Adjust Price", as with items on a mannequin.</summary>
    bool ChooseAdjustPrice();

    /// <summary>Picks "Return to Retainer". Returns false if the menu doesn't have it.</summary>
    bool ChooseReturn();
    void CloseMenu();
    bool DialogOpen { get; }
    long DialogPrice { get; }
    void Fill(long price);
    void Confirm();
    void CloseDialog();
}

/// <summary>
/// Changes approved listings to approved prices. Before touching the price it checks that the window
/// shows the listing's current price, then reads the new price back, then checks the result.
/// </summary>
/// <param name="targets">New price by item, quality, current price and quantity. 0 takes the listing off the
/// market and returns it to the retainer's inventory.</param>
public sealed class Repricer(IRepriceDesk desk, IReadOnlyDictionary<(uint ItemId, bool Hq, long OldPrice, int Quantity), long> targets)
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(5);

    private enum State { Idle, OpeningMenu, OpeningDialog, Filled, Confirming, Removing }

    private readonly HashSet<int> skip = [];
    private State state;
    private MarketEntry current;
    private HashSet<int> slotsBefore = [];
    private long target;
    private int refusedInARow;
    private DateTime stateAt;
    private DateTime? startedAt;
    private DateTime? finishedAt;

    public int Changed { get; private set; }
    public int Removed { get; private set; }
    public int Refused { get; private set; }

    /// <summary>Set when something didn't match. Nothing more happens after that.</summary>
    public string? Fault { get; private set; }

    public void NextRetainer()
    {
        skip.Clear();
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

        // Stays open briefly so the scanner records the new prices.
        if (finishedAt is { } finished)
            return now - finished > Settle + Settle;

        if (now - stateAt < Between)
            return false;

        var late = now - stateAt > GiveUp;
        switch (state)
        {
            case State.Idle:
                if (desk.DialogOpen || desk.MenuOpen)
                    return false;

                if (Next() is not { } next)
                {
                    finishedAt = now;
                    return false;
                }

                current = next;
                target = targets[(next.ItemId, next.Hq, next.Price, next.Quantity)];
                slotsBefore = desk.Entries().Select(e => e.Slot).ToHashSet();
                desk.OpenMenu(next);
                Enter(State.OpeningMenu);
                break;

            case State.OpeningMenu:
                if (desk.MenuOpen)
                {
                    if (target == 0 ? desk.ChooseReturn() : desk.ChooseAdjustPrice())
                    {
                        Enter(target == 0 ? State.Removing : State.OpeningDialog);
                    }
                    else
                    {
                        desk.CloseMenu();
                        Refuse();
                    }
                }
                else if (late)
                {
                    Refuse();
                }

                break;

            case State.OpeningDialog:
                if (desk.DialogOpen)
                {
                    if (desk.DialogPrice != current.Price)
                    {
                        Fault = "The price window opened for a different listing, so nothing was changed.";
                        break;
                    }

                    desk.Fill(target);
                    Enter(State.Filled);
                }
                else if (late)
                {
                    Refuse();
                }

                break;

            case State.Filled:
                if (!desk.DialogOpen)
                {
                    Fault = "The price window closed before the new price was confirmed.";
                }
                else if (desk.DialogPrice != target)
                {
                    Fault = "The price window didn't show the new price, so nothing was confirmed.";
                }
                else
                {
                    desk.Confirm();
                    Enter(State.Confirming);
                }

                break;

            case State.Removing:
                var slotsNow = desk.Entries().Select(e => e.Slot).ToHashSet();
                if (slotsBefore.Any(s => s != current.Slot && !slotsNow.Contains(s)))
                {
                    Fault = "A different listing was taken off the market than intended. It's in that retainer's inventory.";
                }
                else if (!desk.Entries().Any(e => e.Slot == current.Slot && e.ItemId == current.ItemId))
                {
                    Removed++;
                    refusedInARow = 0;
                    skip.Add(current.Slot);
                    Enter(State.Idle);
                }
                else if (late)
                {
                    // Usually the retainer's inventory is full. The listing stays where it was.
                    if (desk.MenuOpen)
                        desk.CloseMenu();
                    Refuse();
                }

                break;

            case State.Confirming:
                if (desk.Entries().Any(e => e.Slot == current.Slot && e.ItemId == current.ItemId && e.Price == target))
                {
                    if (desk.DialogOpen)
                        desk.CloseDialog();
                    Changed++;
                    refusedInARow = 0;
                    skip.Add(current.Slot);
                    Enter(State.Idle);
                }
                else if (late)
                {
                    Fault = $"Couldn't confirm a price change from {current.Price:N0} to {target:N0}. Check this retainer's sell list.";
                }

                break;
        }

        return false;

        void Enter(State next)
        {
            state = next;
            stateAt = now;
        }

        void Refuse()
        {
            skip.Add(current.Slot);
            Refused++;
            if (++refusedInARow >= 3)
                Fault = "Several listings in a row couldn't be opened.";
            Enter(State.Idle);
        }
    }

    private MarketEntry? Next()
    {
        foreach (var entry in desk.Entries())
        {
            if (!skip.Contains(entry.Slot) && targets.TryGetValue((entry.ItemId, entry.Hq, entry.Price, entry.Quantity), out var price)
                && (price == 0 || (price <= Lister.MaxPrice && price != entry.Price)))
                return entry;
        }

        return null;
    }
}
