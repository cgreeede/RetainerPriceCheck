using System;
using System.Collections.Generic;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>One direction of moving items between bags and the open retainer.</summary>
public interface IMoveDesk
{
    /// <summary>The destination has an empty slot.</summary>
    bool HasRoom { get; }

    /// <summary>The next stack to move, leaving out the given ones, or null if there are none.</summary>
    Stack? Next(IReadOnlySet<Stack> except);

    /// <summary>What is in that stack's slot right now, or null if it is empty.</summary>
    Stack? Look(Stack stack);

    /// <summary>Asks the game to move the stack. Returns false if it can't be asked yet.</summary>
    bool Move(Stack stack);

    /// <summary>The stack left its slot.</summary>
    void Done(Stack stack) { }

    /// <summary>The stack didn't move in time and will be skipped.</summary>
    void GaveUp(Stack stack) { }
}

/// <summary>Moves stacks one at a time, waiting for each to leave before starting the next.</summary>
public sealed class StackMover(IMoveDesk desk)
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(3);

    private readonly HashSet<Stack> refused = [];
    private Stack? pending;
    private DateTime pendingSince;
    private DateTime? waitUntil;
    private DateTime? finishedAt;
    private int refusedInARow;

    public int Moved { get; private set; }
    public int Refused { get; private set; }

    /// <summary>The destination ran out of slots.</summary>
    public bool Full { get; private set; }

    public bool NothingLeft { get; private set; }

    /// <summary>Several stacks in a row wouldn't move, so something is wrong.</summary>
    public bool Broken => refusedInARow >= 5;

    /// <summary>Call when a new retainer is about to be opened.</summary>
    public void NextRetainer()
    {
        refused.Clear();
        pending = null;
        waitUntil = null;
        finishedAt = null;
    }

    /// <summary>Call every frame while the retainer's inventory is open. Returns true when done with them.</summary>
    public bool Tick(DateTime now)
    {
        // Give the contents a moment to arrive before touching anything.
        waitUntil ??= now + Settle;

        if (pending is { } moving)
        {
            if (desk.Look(moving) != moving)
            {
                Moved++;
                desk.Done(moving);
                refusedInARow = 0;
                pending = null;
                waitUntil = now + Between;
            }
            else if (now - pendingSince > GiveUp)
            {
                // Usually a unique item that is already at the destination.
                refused.Add(moving);
                Refused++;
                desk.GaveUp(moving);
                refusedInARow++;
                pending = null;
            }

            return false;
        }

        if (now < waitUntil)
            return false;

        // The window stays open briefly so the scanner records what is left.
        if (finishedAt is { } finished)
            return now - finished > Settle + Settle;

        var next = desk.Next(refused);
        NothingLeft = next is null;
        Full = !desk.HasRoom;
        if (next is not { } stack || Full || Broken)
        {
            finishedAt = now;
            return false;
        }

        if (desk.Move(stack))
        {
            pending = stack;
            pendingSince = now;
        }

        return false;
    }
}
