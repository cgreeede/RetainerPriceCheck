using System;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>The two halves of a round: fill the bags from some retainers, then empty them into others.</summary>
public interface ICondenseSteps
{
    bool Ready { get; }
    bool Running { get; }

    /// <summary>The last half ran to its end without a problem.</summary>
    bool LastOk { get; }

    /// <summary>Stacks picked up that are still in the bags.</summary>
    int InBags { get; }

    /// <summary>Items that joined stacks you already carried, so they can't be told apart from yours.</summary>
    int Merged => 0;

    /// <summary>Returns false if no retainer has anything to collect.</summary>
    bool StartCollect();
    StackMover Collected { get; }

    /// <summary>Returns false if there is no retainer to store on.</summary>
    bool StartStore();
    StackMover Stored { get; }
}

/// <summary>Repeats collect and store until the chosen retainers are empty or there is no space.</summary>
public sealed class Condenser(ICondenseSteps steps, DateTime start)
{
    private const int MaxRounds = 40;
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(15);

    private enum Phase { WaitCollect, Collecting, WaitStore, Storing }

    private Phase phase = Phase.WaitCollect;
    private DateTime waitingSince = start;
    private int rounds;

    public int Moved { get; private set; }

    /// <summary>The final message, or null while still working.</summary>
    public string? Result { get; private set; }

    public void Cancel() => End("Stopped.");

    public void Tick(DateTime now)
    {
        if (Result is not null || steps.Running)
            return;

        switch (phase)
        {
            case Phase.WaitCollect:
            case Phase.WaitStore:
                if (!steps.Ready)
                {
                    if (now - waitingSince > ReadyLimit)
                        End("Stopped because the retainer list didn't come back.");
                    return;
                }

                if (phase == Phase.WaitCollect)
                {
                    if (++rounds > MaxRounds)
                        End("Stopped after too many trips.");
                    else if (steps.StartCollect())
                        phase = Phase.Collecting;
                    else
                        End("Done.");
                }
                else if (steps.StartStore())
                {
                    phase = Phase.Storing;
                }
                else
                {
                    End("The retainers you're keeping are full.");
                }

                return;

            case Phase.Collecting:
                if (!steps.LastOk)
                    End("Stopped early.");
                else if (steps.InBags > 0)
                    Wait(Phase.WaitStore);
                else if (steps.Collected.Broken)
                    End("Stopped because several stacks in a row wouldn't move.");
                else if (steps.Collected is { Full: true, Moved: > 0 })
                    Wait(Phase.WaitCollect);
                else
                    End(steps.Collected.Full ? "Your bags are full. Free up at least one slot." : "Done.");
                return;

            default:
                Moved += steps.Stored.Moved;
                if (!steps.LastOk)
                    End("Stopped early.");
                else if (steps.Collected.Broken || steps.Stored.Broken)
                    End("Stopped because several stacks in a row wouldn't move.");
                else if (steps.InBags > 0)
                    End(steps.Stored.NothingLeft
                        ? "Some items couldn't be stored."
                        : "The retainers you're keeping are full.");
                else if (steps.Collected.Full)
                    Wait(Phase.WaitCollect);
                else
                    End("Done.");
                return;
        }

        void Wait(Phase next)
        {
            phase = next;
            waitingSince = now;
        }
    }

    private void End(string message)
    {
        if (Result is not null)
            return;

        Result = $"{message} Moved {Moved} stacks.";
        if (steps.InBags > 0)
            Result += $" {steps.InBags} are still in your bags.";
        if (steps.Merged > 0)
            Result += $" {steps.Merged} items joined stacks you were already carrying, so they stayed with you.";
    }
}
