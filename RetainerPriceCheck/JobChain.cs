using System;
using System.Collections.Generic;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

/// <summary>The bell, as seen by a chain of jobs.</summary>
public interface IChainBell
{
    bool Ready { get; }
    bool Running { get; }
    bool LastOk { get; }
    string? Status { get; }
}

/// <summary>
/// Runs bell jobs one after another, each waiting for the retainer list to come back. Stops if one
/// doesn't finish cleanly, so a later step never acts on the result of a failed one.
/// </summary>
/// <param name="steps">Each starts its job, or returns false when it has nothing to do.</param>
public sealed class JobChain(IChainBell bell, IReadOnlyList<Func<bool>> steps, DateTime start)
{
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(15);

    private readonly List<string> reports = [];
    private int index = -1;
    private bool started;
    private DateTime waitingSince = start;

    /// <summary>The final message, or null while still working.</summary>
    public string? Result { get; private set; }

    public void Cancel() => End("Stopped.");

    public void Tick(DateTime now)
    {
        if (Result is not null || bell.Running)
            return;

        if (started)
        {
            started = false;
            if (bell.Status is { } status)
                reports.Add(status);
            if (!bell.LastOk)
            {
                End("Stopped early, so the next step didn't run.");
                return;
            }

            waitingSince = now;
        }

        if (index + 1 >= steps.Count)
        {
            End(null);
            return;
        }

        if (!bell.Ready)
        {
            if (now - waitingSince > ReadyLimit)
                End("Stopped because the retainer list didn't come back.");
            return;
        }

        started = steps[++index]();
    }

    private void End(string? problem)
    {
        if (Result is not null)
            return;

        if (problem is not null)
            reports.Add(problem);
        Result = reports.Count == 0 ? "Nothing needed doing." : string.Join(" ", reports);
    }
}
