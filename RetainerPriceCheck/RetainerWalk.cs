using System;
using System.Collections.Generic;

namespace RetainerPriceCheck;

// No Dalamud references in this file, so it can be tested outside the game.

public enum WalkStep { None, OpenRetainer, AdvanceTalk, ChooseTask, CloseTask, ChooseQuit, GiveUpBuyback, Finished, TimedOut }

/// <summary>What is on screen right now.</summary>
public readonly record struct BellScreen(
    bool RetainerList, bool Talk, bool MenuHasTask, bool MenuHasQuit, bool TaskWindow, bool TaskDone,
    bool BuybackPrompt = false);

/// <summary>
/// Decides the next step when visiting each retainer: open them, open the window the task needs, wait for
/// the task, close it, quit, repeat. Anything unexpected on screen means doing nothing until the time limit.
/// </summary>
public sealed class RetainerWalk(IReadOnlyList<int> retainers, DateTime start)
{
    private static readonly TimeSpan BetweenSteps = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan BeforeRepeat = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private enum Phase { Pick, Enter, Task, Leave }

    private Phase phase = Phase.Pick;
    private WalkStep lastStep;
    private DateTime lastStepAt = start;
    private DateTime phaseAt = start;

    public int Position { get; private set; }
    public int Count => retainers.Count;
    public int Skipped { get; private set; }

    /// <summary>List row of the retainer being visited.</summary>
    public int Current => retainers[Position];

    /// <summary>Set to finish after leaving the current retainer.</summary>
    public bool EndEarly { get; set; }

    /// <summary>Restarts the time limit. Call when a long task makes progress.</summary>
    public void KeepAlive(DateTime now) => phaseAt = now;

    public WalkStep Next(BellScreen screen, DateTime now)
    {
        if (now - phaseAt > Limit)
            return WalkStep.TimedOut;

        var step = Decide(screen);
        if (step == WalkStep.Finished)
            return step;

        if (step == WalkStep.None || now - lastStepAt < (step == lastStep ? BeforeRepeat : BetweenSteps))
            return WalkStep.None;

        lastStep = step;
        lastStepAt = now;

        switch (step)
        {
            case WalkStep.OpenRetainer: Enter(Phase.Enter); break;
            case WalkStep.ChooseTask: Enter(Phase.Task); break;
            case WalkStep.CloseTask when phase == Phase.Task: Enter(Phase.Leave); break;
            case WalkStep.ChooseQuit when phase == Phase.Enter:
                Skipped++;
                Enter(Phase.Leave);
                break;
        }

        return step;

        void Enter(Phase next)
        {
            phase = next;
            phaseAt = now;
        }
    }

    private WalkStep Decide(BellScreen screen)
    {
        if (phase == Phase.Leave && screen is { RetainerList: true, TaskWindow: false, Talk: false, MenuHasQuit: false, BuybackPrompt: false })
        {
            phase = Phase.Pick;
            Position++;
        }

        switch (phase)
        {
            case Phase.Pick:
                if (Position >= Count || EndEarly)
                    return WalkStep.Finished;
                return screen.RetainerList ? WalkStep.OpenRetainer : WalkStep.None;

            case Phase.Enter:
                if (screen.Talk)
                    return WalkStep.AdvanceTalk;
                if (!screen.MenuHasQuit)
                    return WalkStep.None;
                // This retainer doesn't offer what the task needs.
                return screen.MenuHasTask ? WalkStep.ChooseTask : WalkStep.ChooseQuit;

            case Phase.Task:
                return screen is { TaskWindow: true, TaskDone: true } ? WalkStep.CloseTask : WalkStep.None;

            default:
                if (screen.BuybackPrompt)
                    return WalkStep.GiveUpBuyback;
                if (screen.TaskWindow)
                    return WalkStep.CloseTask;
                if (screen.Talk)
                    return WalkStep.AdvanceTalk;
                return screen.MenuHasQuit ? WalkStep.ChooseQuit : WalkStep.None;
        }
    }
}
