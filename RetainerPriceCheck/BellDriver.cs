using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace RetainerPriceCheck;

/// <summary>
/// Visits retainers at a summoning bell and runs a job at each one. Menu entries are matched by the game's own text, so it can't pick a different one.
/// </summary>
public sealed unsafe class BellDriver : IChainBell
{
    // Row of the game's Addon text sheet.
    private const uint QuitText = 2383;

    private RetainerWalk? walk;
    private IBellJob? job;
    private int closeAttempts;
    private bool working;
    private string taskText = "";
    private string quitText = "";

    public bool Running => walk is not null;
    public string? Status { get; private set; }

    /// <summary>The last job ran to its end without a problem.</summary>
    public bool LastOk { get; private set; }

    bool IChainBell.Ready => CanStart;

    public bool CanStart => !Running && Plugin.Condition[ConditionFlag.OccupiedSummoningBell]
        && InventoryScanner.IsOpen("RetainerList");

    /// <summary>Returns false if it couldn't start.</summary>
    /// <param name="retainers">Retainers worth visiting, or null for all of them.</param>
    public bool Start(IBellJob newJob, IReadOnlySet<ulong>? retainers = null)
    {
        if (!CanStart)
            return false;

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return false;

        var rows = new List<int>();
        for (var i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex((uint)i);
            if (retainer != null && retainer->RetainerId != 0 && retainer->Available
                && (retainers is null || retainers.Contains(retainer->RetainerId)))
                rows.Add(i);
        }

        if (rows.Count == 0)
        {
            Status = "No available retainers to visit.";
            return false;
        }

        var sheet = Plugin.DataManager.GetExcelSheet<Addon>();
        taskText = FirstText(sheet.GetRow(newJob.MenuText));
        quitText = FirstText(sheet.GetRow(QuitText));
        if (taskText.Length < 3 || quitText.Length < 2)
        {
            Status = "Couldn't read the retainer menu's text.";
            return false;
        }

        job = newJob;
        walk = new RetainerWalk(rows, DateTime.UtcNow);
        Status = null;
        LastOk = false;
        return true;
    }

    public void Cancel() => Stop("Stopped. You may need to close the retainer's menu.");

    private void Stop(string? problem)
    {
        if (walk is { } ended && job is { } done)
        {
            Status = done.Report(problem, ended.Position - ended.Skipped);
            LastOk = problem is null;
        }

        walk = null;
        job = null;
    }

    /// <summary>Call every frame on the framework thread.</summary>
    public void Tick()
    {
        if (walk is not { } current || job is not { } active)
            return;

        try
        {
            if (!Plugin.Condition[ConditionFlag.OccupiedSummoningBell])
            {
                Stop("Stopped because you left the summoning bell.");
                return;
            }

            var windowOpen = active.Windows.Any(InventoryScanner.IsOpen);
            var entry = FindMenuEntry(taskText);
            var quit = FindMenuEntry(quitText);
            var now = DateTime.UtcNow;

            var taskDone = false;
            if (working && windowOpen)
            {
                var before = active.Progress;
                taskDone = active.Tick(now);
                if (active.Progress != before)
                    current.KeepAlive(now);
                if (active.Fault is { } fault)
                {
                    Plugin.Log.Warning("Retainer visit stopped: {Fault}", fault);
                    Plugin.Chat.PrintError(fault, "Price Check");
                    Stop(fault);
                    return;
                }

                current.EndEarly = active.EndEarly;
            }

            var screen = new BellScreen(InventoryScanner.IsOpen("RetainerList"), InventoryScanner.IsOpen("Talk"),
                entry >= 0, quit >= 0, windowOpen, taskDone,
                active.LeavesBuyback && SalePrompt.IsBuybackReminder);

            var step = current.Next(screen, now);
            if (step != WalkStep.None)
                Plugin.Log.Debug("Retainer visit {Position}/{Count}: {Step}", current.Position + 1, current.Count, step);

            switch (step)
            {
                case WalkStep.OpenRetainer:
                    working = false;
                    active.NextRetainer();
                    OpenRetainer(current.Current);
                    break;
                case WalkStep.AdvanceTalk:
                    AdvanceTalk();
                    break;
                case WalkStep.ChooseTask:
                    closeAttempts = 0;
                    working = true;
                    ChooseMenuEntry(entry);
                    break;
                case WalkStep.CloseTask:
                    working = false;
                    CloseWindow(active.Windows);
                    break;
                case WalkStep.ChooseQuit:
                    ChooseMenuEntry(quit);
                    break;
                case WalkStep.GiveUpBuyback:
                    SalePrompt.Answer(true);
                    break;
                case WalkStep.Finished:
                    Stop(null);
                    break;
                case WalkStep.TimedOut:
                    Plugin.Log.Warning("Retainer visit timed out at {Position}/{Count}: {Screen}",
                        current.Position + 1, current.Count, screen);
                    Stop($"Got stuck on retainer {current.Position + 1} of {current.Count}. Close their menu and try again.");
                    break;
                default:
                    Status = $"{active.Verb} retainer {Math.Min(current.Position + 1, current.Count)} of {current.Count}..."
                        + (active.Progress > 0 ? $" {active.Progress} stacks so far." : "");
                    break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Retainer visit failed");
            Stop("Stopped because of an error. Details are in /xllog.");
        }
    }

    /// <summary>The fixed start of a menu text, without parts the game fills in such as "(Slots filled: 12)".</summary>
    private static string FirstText(Addon row)
    {
        foreach (var payload in row.Text)
        {
            if (payload.Type == ReadOnlySePayloadType.Text)
                return Encoding.UTF8.GetString(payload.Body.Span).Trim();
        }

        return "";
    }

    private static T* Find<T>(string name) where T : unmanaged
        => InventoryScanner.IsOpen(name) ? (T*)Plugin.GameGui.GetAddonByName(name).Address : null;

    private static void OpenRetainer(int row)
    {
        var addon = Find<AtkUnitBase>("RetainerList");
        if (addon == null)
            return;

        // The same message the list sends when a row is clicked.
        var values = stackalloc AtkValue[4];
        for (var i = 0; i < 4; i++)
            values[i] = default;
        values[0].Type = AtkValueType.Int;
        values[0].Int = 2;
        values[1].Type = AtkValueType.UInt;
        values[1].UInt = (uint)row;
        addon->FireCallback(4, values, true);
    }

    private void CloseWindow(string[] windows)
    {
        if (closeAttempts++ == 0)
        {
            AgentModule.Instance()->GetAgentByInternalId(AgentId.Retainer)->Hide();
            return;
        }

        // Still open after the first try, so close the window directly.
        foreach (var name in windows)
        {
            var addon = Find<AtkUnitBase>(name);
            if (addon != null)
                addon->Close(true);
        }
    }

    private static int FindMenuEntry(string text)
    {
        var addon = Find<AddonSelectString>("SelectString");
        if (addon == null || text.Length == 0)
            return -1;

        ref var menu = ref addon->PopupMenu;
        for (var i = 0; i < menu.EntryCount; i++)
        {
            var entry = (nint)menu.EntryNames[i].Value;
            if (entry != 0 && MemoryHelper.ReadSeStringNullTerminated(entry).TextValue.Trim().StartsWith(text, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static void ChooseMenuEntry(int index)
    {
        var addon = Find<AddonSelectString>("SelectString");
        if (addon == null || index < 0)
            return;

        var value = new AtkValue { Type = AtkValueType.Int, Int = index };
        ((AtkUnitBase*)addon)->FireCallback(1, &value, true);
    }

    private static void AdvanceTalk()
    {
        var addon = Find<AtkUnitBase>("Talk");
        if (addon == null)
            return;

        var e = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target = &AtkStage.Instance()->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        var data = default(AtkEventData);
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, &e, &data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, &e, &data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, &e, &data);
    }
}
