using System;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>The steps of listing from retainers, moving extras from full sell lists to ones with room.</summary>
public interface IRelistSteps
{
    bool Ready { get; }
    bool Running { get; }

    /// <summary>The last step ran to its end without a problem.</summary>
    bool LastOk { get; }

    /// <summary>Stacks listed so far, across all steps.</summary>
    int Listed { get; }

    /// <summary>Ticked stacks still on retainers whose sell lists are full.</summary>
    int Leftover { get; }

    /// <summary>Free sell list slots across your retainers.</summary>
    int FreeListings { get; }

    /// <summary>Ticked stacks taken off retainers that are waiting in your bags.</summary>
    int InBags { get; }

    int FreeBagSlots { get; }

    /// <summary>Each retainer lists its own ticked items. Returns false if none need visiting.</summary>
    bool StartListOwn();

    /// <summary>Takes ticked items off full retainers. Returns false if it couldn't start.</summary>
    bool StartCollect();

    /// <summary>Lists what was taken off on retainers with room. Returns false if it couldn't start.</summary>
    bool StartListBags();
}

/// <summary>
/// Lists ticked items from each retainer. Items left on a retainer with a full sell list are carried in
/// your bags to retainers with room and listed there, a bagful at a time.
/// </summary>
public sealed class Relister(IRelistSteps steps, DateTime start)
{
    private const int MaxRounds = 10;
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(15);

    private enum Phase { WaitOwn, Own, Check, Collect, ListBags }

    private Phase phase = Phase.WaitOwn;
    private DateTime waitingSince = start;
    private int rounds;
    private int listedBefore;

    /// <summary>The final message, or null while still working.</summary>
    public string? Result { get; private set; }

    public string Doing => phase switch
    {
        Phase.Collect => "Taking items off full retainers.",
        Phase.ListBags => "Listing them on retainers with room.",
        _ => "Listing.",
    };

    public void Cancel() => End("Stopped.");

    public void Tick(DateTime now)
    {
        if (Result is not null || steps.Running)
            return;

        if (phase is Phase.WaitOwn or Phase.Check && !steps.Ready)
        {
            if (now - waitingSince > ReadyLimit)
                End("Stopped because the retainer list didn't come back.");
            return;
        }

        switch (phase)
        {
            case Phase.WaitOwn:
                if (steps.StartListOwn())
                    phase = Phase.Own;
                else
                    Next();
                return;

            case Phase.Own:
                if (!steps.LastOk)
                    End("Stopped early.");
                else
                    Wait();
                return;

            case Phase.Collect:
                if (!steps.LastOk)
                    End("Stopped early.");
                else if (steps.InBags == 0)
                    End("Couldn't take any items off the full retainers.");
                else
                    Wait();
                return;

            case Phase.ListBags:
                if (!steps.LastOk)
                    End("Stopped early.");
                else if (steps.Listed == listedBefore)
                    End("Nothing more could be listed.");
                else
                    Wait();
                return;

            default:
                Next();
                return;
        }

        void Wait()
        {
            phase = Phase.Check;
            waitingSince = now;
        }
    }

    private void Next()
    {
        if (steps.InBags > 0)
        {
            if (steps.FreeListings == 0)
                End("Every retainer's sell list is full.");
            else if (Round() && steps.StartListBags())
                Begin(Phase.ListBags);
            else if (Result is null)
                End("Couldn't start listing from your bags.");
            return;
        }

        if (steps.Leftover == 0)
            End("Done.");
        else if (steps.FreeListings == 0)
            End("Every retainer's sell list is full.");
        else if (steps.FreeBagSlots == 0)
            End("Your bags are full, so nothing could be carried over.");
        else if (Round() && steps.StartCollect())
            Begin(Phase.Collect);
        else if (Result is null)
            End("Couldn't take items off the full retainers.");
    }

    private bool Round()
    {
        if (++rounds <= MaxRounds * 2)
            return true;
        End("Stopped after too many trips.");
        return false;
    }

    private void Begin(Phase next)
    {
        listedBefore = steps.Listed;
        phase = next;
    }

    private void End(string message)
    {
        if (Result is not null)
            return;

        Result = $"{message} Listed {steps.Listed} stacks.";
        if (steps.InBags > 0)
            Result += $" {steps.InBags} stacks taken off retainers are in your bags.";
        if (message != "Done." && steps.Leftover > 0)
            Result += $" {steps.Leftover} ticked stacks are still on full retainers.";
    }
}
