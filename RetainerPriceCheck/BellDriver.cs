using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace RetainerPriceCheck;

/// <summary>
/// Visits each retainer at a summoning bell so the scanner can read them. It only opens and closes
/// menus. Menu entries are matched by the game's own text, so it can't pick a different one.
/// </summary>
public sealed unsafe class BellDriver(InventoryScanner scanner)
{
    // Rows of the game's Addon text sheet.
    private const uint SellFromInventoryText = 2380;
    private const uint QuitText = 2383;

    private RetainerWalk? walk;
    private int closeAttempts;
    private string sellText = "";
    private string quitText = "";

    public bool Running => walk is not null;
    public string? Status { get; private set; }

    public bool CanStart => !Running && Plugin.Condition[ConditionFlag.OccupiedSummoningBell]
        && InventoryScanner.IsOpen("RetainerList");

    public void Start()
    {
        if (!CanStart)
            return;

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return;

        var rows = new List<int>();
        for (var i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex((uint)i);
            if (retainer != null && retainer->RetainerId != 0 && retainer->Available)
                rows.Add(i);
        }

        if (rows.Count == 0)
        {
            Status = "No available retainers to scan.";
            return;
        }

        var sheet = Plugin.DataManager.GetExcelSheet<Addon>();
        sellText = sheet.GetRow(SellFromInventoryText).Text.ExtractText().Trim();
        quitText = sheet.GetRow(QuitText).Text.ExtractText().Trim();
        walk = new RetainerWalk(rows, DateTime.UtcNow);
        Status = null;
    }

    public void Stop(string status)
    {
        walk = null;
        Status = status;
    }

    /// <summary>Call every frame on the framework thread.</summary>
    public void Tick()
    {
        if (walk is not { } current)
            return;

        try
        {
            if (!Plugin.Condition[ConditionFlag.OccupiedSummoningBell])
            {
                Stop("Scan stopped because you left the summoning bell.");
                return;
            }

            var sell = FindMenuEntry(sellText);
            var quit = FindMenuEntry(quitText);
            var screen = new BellScreen(InventoryScanner.IsOpen("RetainerList"), InventoryScanner.IsOpen("Talk"),
                sell >= 0, quit >= 0, InventoryScanner.IsOpen("RetainerSellList"), scanner.SellListScanned);

            var step = current.Next(screen, DateTime.UtcNow);
            if (step != WalkStep.None)
                Plugin.Log.Debug("Retainer scan {Position}/{Count}: {Step}", current.Position + 1, current.Count, step);

            switch (step)
            {
                case WalkStep.OpenRetainer:
                    OpenRetainer(current.Current);
                    break;
                case WalkStep.AdvanceTalk:
                    AdvanceTalk();
                    break;
                case WalkStep.ChooseSell:
                    scanner.SellListScanned = false;
                    closeAttempts = 0;
                    ChooseMenuEntry(sell);
                    break;
                case WalkStep.CloseSellList:
                    CloseSellList();
                    break;
                case WalkStep.ChooseQuit:
                    ChooseMenuEntry(quit);
                    break;
                case WalkStep.Finished:
                    var skipped = current.Skipped > 0 ? $" Skipped {current.Skipped} that can't sell items." : "";
                    Stop($"Scanned {current.Count - current.Skipped} retainers.{skipped}");
                    break;
                case WalkStep.TimedOut:
                    Plugin.Log.Warning("Retainer scan timed out at {Position}/{Count}: {Screen}",
                        current.Position + 1, current.Count, screen);
                    Stop($"Scan got stuck on retainer {current.Position + 1} of {current.Count}. Close their menu and try again.");
                    break;
                default:
                    Status = $"Scanning retainer {Math.Min(current.Position + 1, current.Count)} of {current.Count}...";
                    break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Retainer scan failed");
            Stop("Scan stopped because of an error. Details are in /xllog.");
        }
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

    private void CloseSellList()
    {
        if (closeAttempts++ == 0)
        {
            AgentModule.Instance()->GetAgentByInternalId(AgentId.Retainer)->Hide();
            return;
        }

        // Still open after the first try, so close the window directly.
        var addon = Find<AtkUnitBase>("RetainerSellList");
        if (addon != null)
            addon->Close(true);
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
            if (entry != 0 && MemoryHelper.ReadSeStringNullTerminated(entry).TextValue.Trim() == text)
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
