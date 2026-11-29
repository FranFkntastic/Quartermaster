using System.Diagnostics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Franthropy.Dalamud.Automation.Retainers;
using Lumina.Excel.Sheets;

namespace RQ.Automation;

/// <summary>
/// Shows a retainer's Sale History (its last 20 sales) for a moment during a market-run visit, so the
/// server's answer reaches whatever reads it (MarketMafioso records it for its host). Read-only: it
/// selects "View sale history." from the retainer's command menu, waits for the answer, and closes
/// the window back to that menu. It never throws for a capture problem; it reports one at Warning
/// and lets the visit carry on.
/// </summary>
/// <remarks>Consumer-local until Franthropy's retainer session offers a sale-history step.</remarks>
internal sealed class RetainerSaleHistoryVisit : IDisposable
{
    private const string HistoryAddon = "RetainerHistory";
    private const string SelectString = "SelectString";
    private const uint ViewSaleHistoryRow = 2382;
    private const uint EntrustItemsRow = 2378;
    // The visit step (open retainer + this + open sale list) shares a 15 s deadline.
    private static readonly TimeSpan SkipAfterOpening = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(3);
    // The server answers in well under a second; the window shows the previous retainer's rows until then.
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SetupSettle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(2);

    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IDataManager dataManager;
    private readonly IAddonLifecycle addonLifecycle;
    private readonly Func<bool> hasReader;
    private readonly Action<string> warning;
    private long updatedAtTicks;

    public RetainerSaleHistoryVisit(
        IFramework framework,
        IGameGui gameGui,
        IDataManager dataManager,
        IAddonLifecycle addonLifecycle,
        Func<bool> hasReader,
        Action<string> warning)
    {
        this.framework = framework;
        this.gameGui = gameGui;
        this.dataManager = dataManager;
        this.addonLifecycle = addonLifecycle;
        this.hasReader = hasReader;
        this.warning = warning;
        addonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, HistoryAddon, OnHistoryUpdated);
        addonLifecycle.RegisterListener(AddonEvent.PostRefresh, HistoryAddon, OnHistoryUpdated);
    }

    private void OnHistoryUpdated(AddonEvent type, AddonArgs args) =>
        Interlocked.Exchange(ref updatedAtTicks, Stopwatch.GetTimestamp());

    /// <summary>Runs at the retainer's command menu. Leaves the game at that menu whenever it can.</summary>
    public async Task CaptureAsync(ulong retainerId, string retainerName, TimeSpan openingTook, CancellationToken token)
    {
        if (!hasReader())
            return;

        if (openingTook >= SkipAfterOpening)
        {
            Report(retainerId, retainerName, "Skipped",
                $"opening the retainer took {openingTook.TotalSeconds:0.0}s, so there was no room left in the visit step for it");
            return;
        }

        var opened = false;
        string? problem = null;
        try
        {
            var selected = await framework.RunOnTick(() => SelectViewSaleHistory(retainerId), cancellationToken: token).ConfigureAwait(false);
            if (selected is not null)
            {
                Report(retainerId, retainerName, "NotOpened", selected);
                return;
            }

            opened = true;
            if (!await WaitAsync(IsHistoryReady, OpenLimit, token).ConfigureAwait(false))
            {
                problem = $"the Sale History window did not open within {OpenLimit.TotalSeconds:0}s";
                return;
            }

            // An update after the window has settled is the server's answer landing. Running out of
            // time is not a failure here: the reader looks once more as the window closes and names a miss itself.
            var readyAt = Stopwatch.GetTimestamp();
            var settle = (long)(Stopwatch.Frequency * SetupSettle.TotalSeconds);
            await WaitAsync(() => Interlocked.Read(ref updatedAtTicks) - readyAt >= settle, AnswerLimit, token).ConfigureAwait(false);

            // Let the reader take the rows on the frame after the update.
            await framework.DelayTicks(2, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            problem = "the visit step was cancelled while Sale History was open";
            throw;
        }
        catch (Exception exception)
        {
            problem = $"{exception.GetType().Name}: {exception.Message}";
        }
        finally
        {
            if (opened)
            {
                var closed = await CloseAsync().ConfigureAwait(false);
                if (closed is not null)
                    problem = problem is null ? closed : $"{problem}; {closed}";
            }

            if (problem is not null)
                Report(retainerId, retainerName, "Failed", problem);
        }
    }

    private void Report(ulong retainerId, string retainerName, string outcome, string reason) =>
        warning($"MarketRunSaleHistoryNotCaptured: retainer={retainerName} (id {retainerId}) outcome={outcome}: {reason}. The run continues.");

    // Never cancelled by the visit token: a window left open would block the rest of the visit.
    private async Task<string?> CloseAsync()
    {
        try
        {
            await framework.RunOnTick(CloseHistoryWindow).ConfigureAwait(false);
            if (await WaitAsync(IsCommandMenuReady, CloseLimit, CancellationToken.None).ConfigureAwait(false))
                return null;

            // Stock teardown for the retainer's own windows, as Franthropy uses for the sale list.
            await framework.RunOnTick(HideRetainerAgent).ConfigureAwait(false);
            return await WaitAsync(IsCommandMenuReady, CloseLimit, CancellationToken.None).ConfigureAwait(false)
                ? null
                : $"the retainer command menu did not come back within {CloseLimit.TotalSeconds * 2:0}s of closing Sale History " +
                  $"({(IsAddonVisible(HistoryAddon) ? "Sale History is still open" : "Sale History is closed")})";
        }
        catch (Exception exception)
        {
            return $"closing Sale History failed ({exception.GetType().Name}: {exception.Message})";
        }
    }

    private async Task<bool> WaitAsync(Func<bool> predicate, TimeSpan limit, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (await framework.RunOnTick(predicate, cancellationToken: token).ConfigureAwait(false))
                return true;
            if (clock.Elapsed >= limit)
                return false;
            await framework.DelayTicks(1, token).ConfigureAwait(false);
        }
    }

    // Framework thread. Null when "View sale history." was selected for the expected retainer.
    private unsafe string? SelectViewSaleHistory(ulong retainerId)
    {
        var manager = RetainerManager.Instance();
        var active = manager == null ? null : manager->GetActiveRetainer();
        if (active == null || active->RetainerId != retainerId)
            return "the open retainer is not the one being visited, so its sales could not be attributed";

        var menu = gameGui.GetAddonByName<AddonSelectString>(SelectString, 1);
        if (menu == null || !menu->AtkUnitBase.IsReady || !menu->AtkUnitBase.IsVisible)
            return "the retainer command menu was not showing";
        var index = FindEntry(menu, AddonText(ViewSaleHistoryRow));
        if (index < 0)
            return "the retainer command menu has no \"View sale history.\" entry";

        menu->AtkUnitBase.FireCallbackInt(index);
        return null;
    }

    private unsafe void CloseHistoryWindow()
    {
        var addon = gameGui.GetAddonByName<AtkUnitBase>(HistoryAddon, 1);
        if (addon != null && addon->IsVisible)
            addon->Close(true);
    }

    private static unsafe void HideRetainerAgent()
    {
        var module = AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(AgentId.Retainer);
        if (agent != null && agent->IsAgentActive())
            agent->Hide();
    }

    private bool IsHistoryReady() => IsAddonReady(HistoryAddon);

    private unsafe bool IsCommandMenuReady()
    {
        if (IsAddonVisible(HistoryAddon))
            return false;
        var menu = gameGui.GetAddonByName<AddonSelectString>(SelectString, 1);
        return menu != null && menu->AtkUnitBase.IsReady && menu->AtkUnitBase.IsVisible &&
               FindEntry(menu, AddonText(EntrustItemsRow)) >= 0;
    }

    private unsafe bool IsAddonReady(string name)
    {
        var addon = gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    private unsafe bool IsAddonVisible(string name)
    {
        var addon = gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsVisible;
    }

    private static unsafe int FindEntry(AddonSelectString* addon, string target)
    {
        var popup = addon->PopupMenu.PopupMenu;
        for (var index = 0; index < popup.EntryCount; index++)
            if (RetainerUiAutomationText.IsSelectStringEntryMatch(popup.EntryNames[index].ToString(), target))
                return index;
        return -1;
    }

    private string AddonText(uint row) => dataManager.GetExcelSheet<Addon>().GetRow(row).Text.ExtractText();

    public void Dispose()
    {
        addonLifecycle.UnregisterListener(AddonEvent.PostRefresh, HistoryAddon, OnHistoryUpdated);
        addonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, HistoryAddon, OnHistoryUpdated);
    }
}
