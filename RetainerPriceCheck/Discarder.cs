using System;
using System.Collections.Generic;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>The parts of the game that discarding needs.</summary>
public interface IDiscardDesk
{
    /// <summary>What is in that stack's slot right now, or null if it is empty.</summary>
    Stack? Look(Stack stack);

    /// <summary>Opens the game's own "Discard?" question for the stack.</summary>
    void Request(Stack stack);

    bool PromptOpen { get; }

    /// <summary>The open question is about exactly this item and quantity.</summary>
    bool PromptIsFor(Stack stack);

    void Answer(bool yes);
}

/// <summary>
/// Discards approved stacks one at a time through the game's own question. A stack is only touched if
/// its slot still holds exactly what was approved, and the question must name that same item.
/// </summary>
public sealed class Discarder(IDiscardDesk desk, IReadOnlyList<Stack> approved)
{
    private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(5);

    private enum State { Idle, Asking, Confirming }

    private State state;
    private int next;
    private Stack current;
    private DateTime stateAt;

    public int Discarded { get; private set; }
    public int Skipped { get; private set; }
    public int Count => approved.Count;
    public string? Fault { get; private set; }
    public bool Finished { get; private set; }

    public void Tick(DateTime now)
    {
        if (Finished || Fault is not null || now - stateAt < Between && state == State.Idle)
            return;

        var late = now - stateAt > GiveUp;
        switch (state)
        {
            case State.Idle:
                if (desk.PromptOpen)
                    return;

                while (next < approved.Count && desk.Look(approved[next]) != approved[next])
                {
                    // Moved or changed since you approved it.
                    next++;
                    Skipped++;
                }

                if (next >= approved.Count)
                {
                    Finished = true;
                    return;
                }

                current = approved[next++];
                desk.Request(current);
                Enter(State.Asking);
                return;

            case State.Asking:
                if (desk.PromptOpen)
                {
                    if (!desk.PromptIsFor(current))
                    {
                        desk.Answer(false);
                        Fault = "The game asked about a different item, so nothing was discarded.";
                        return;
                    }

                    desk.Answer(true);
                    Enter(State.Confirming);
                }
                else if (late)
                {
                    Fault = "The game didn't ask to confirm the discard. Step away from the summoning bell and close other windows, then try again.";
                }

                return;

            default:
                if (desk.Look(current) is null)
                {
                    Discarded++;
                    Enter(State.Idle);
                }
                else if (late)
                {
                    Fault = "An item didn't disappear after confirming. Check your inventory.";
                }

                return;
        }

        void Enter(State s)
        {
            state = s;
            stateAt = now;
        }
    }

    public void Cancel()
    {
        if (!Finished && Fault is null)
            Fault = "Stopped.";
    }

    public string Report()
    {
        var text = $"Discarded {Discarded} stacks.";
        if (Fault is not null)
            text += $" {Fault}";
        if (Skipped > 0)
            text += $" Skipped {Skipped} that had moved or changed.";
        return text;
    }
}
