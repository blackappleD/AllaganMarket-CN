using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using AllaganMarket.GameInterop;
using AllaganMarket.Models;
using AllaganMarket.Services.Interfaces;
using AllaganMarket.Settings;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Microsoft.Extensions.Hosting;

using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace AllaganMarket.Services;

/// <summary>
/// Runs the retainer repricing flow through addon callbacks. No OS mouse or keyboard input is generated.
/// </summary>
public sealed class AutoUndercutService : IHostedService, IDisposable
{
    // EObj ids of the summoning bells in cities and inns.
    private static readonly uint[] SummoningBellIds = [2000401, 2000441];

    // Housing bells are furniture without those ids, so they are matched by their localized name.
    private static readonly string[] SummoningBellNames =
        ["传唤铃", "Summoning Bell", "呼び鈴", "Krämerklingel", "Sonnette"];

    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IAddonLifecycle addonLifecycle;
    private readonly IPluginLog pluginLog;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly ICharacterMonitorService characterMonitorService;
    private readonly MarketPriceUpdaterService marketPriceUpdaterService;
    private readonly SaleTrackerService saleTrackerService;
    private readonly UndercutService undercutService;
    private readonly Configuration configuration;
    private readonly MaximumAutoUndercutPercentageSetting maximumAutoUndercutPercentageSetting;
    private readonly RaisePriceWhenLowestSetting raisePriceWhenLowestSetting;

    // Lazy because AutoListingService depends on this service to block manual runs during automation.
    private readonly Lazy<AutoListingService> autoListingService;

    private CancellationTokenSource? cancellationTokenSource;
    private int marketBoardRetryRequested;
    private long lastProcessedMarketItemId = -1;

    public AutoUndercutService(
        IFramework framework,
        IGameGui gameGui,
        IAddonLifecycle addonLifecycle,
        IPluginLog pluginLog,
        IObjectTable objectTable,
        ICondition condition,
        ICharacterMonitorService characterMonitorService,
        MarketPriceUpdaterService marketPriceUpdaterService,
        SaleTrackerService saleTrackerService,
        UndercutService undercutService,
        Configuration configuration,
        MaximumAutoUndercutPercentageSetting maximumAutoUndercutPercentageSetting,
        RaisePriceWhenLowestSetting raisePriceWhenLowestSetting,
        Lazy<AutoListingService> autoListingService)
    {
        this.framework = framework;
        this.gameGui = gameGui;
        this.addonLifecycle = addonLifecycle;
        this.pluginLog = pluginLog;
        this.objectTable = objectTable;
        this.condition = condition;
        this.characterMonitorService = characterMonitorService;
        this.marketPriceUpdaterService = marketPriceUpdaterService;
        this.saleTrackerService = saleTrackerService;
        this.undercutService = undercutService;
        this.configuration = configuration;
        this.maximumAutoUndercutPercentageSetting = maximumAutoUndercutPercentageSetting;
        this.raisePriceWhenLowestSetting = raisePriceWhenLowestSetting;
        this.autoListingService = autoListingService;
    }

    /// <summary>
    /// Raised when a run begins, before the first retainer is opened.
    /// </summary>
    public event Action? Started;

    /// <summary>
    /// Raised when a run ends. The argument is true when every selected retainer was visited,
    /// false when the run was cancelled or failed.
    /// </summary>
    public event Action<bool>? Finished;

    public bool IsRunning { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Talk can be created and refreshed several times while the retainer's
        // greeting/dialogue is being displayed.  Advancing it from both events
        // mirrors TextAdvance and keeps the automation from getting stuck on a
        // transient Talk addon.
        this.addonLifecycle.RegisterListener(AddonEvent.PostSetup, "Talk", this.OnTalkUpdated);
        this.addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "Talk", this.OnTalkUpdated);
        this.marketPriceUpdaterService.MarketBoardItemRequestReceived += this.MarketBoardItemRequestReceived;
        this.undercutService.MarketOfferingsProcessed += this.OnMarketOfferingsProcessed;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        this.cancellationTokenSource?.Cancel();
        this.addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "Talk", this.OnTalkUpdated);
        this.addonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "Talk", this.OnTalkUpdated);
        this.marketPriceUpdaterService.MarketBoardItemRequestReceived -= this.MarketBoardItemRequestReceived;
        this.undercutService.MarketOfferingsProcessed -= this.OnMarketOfferingsProcessed;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        this.cancellationTokenSource?.Cancel();
        this.cancellationTokenSource?.Dispose();
    }

    public bool Start()
    {
        return this.Start(null);
    }

    /// <summary>
    /// Starts the automation flow. With <paramref name="retainerIds"/> null the retainers whose auto-undercut or
    /// auto-listing box is ticked are used; otherwise exactly the given retainers of the active character are
    /// repriced regardless of the box. Retainers with auto-listing enabled are then topped up to their sale
    /// template after repricing.
    /// </summary>
    /// <returns>true when a run was started.</returns>
    public bool Start(IReadOnlyCollection<ulong>? retainerIds)
    {
        if (this.IsRunning || !this.characterMonitorService.IsLoggedIn)
        {
            return false;
        }

        var activeCharacter = this.characterMonitorService.ActiveCharacter;
        if (activeCharacter == null)
        {
            return false;
        }

        var retainers = this.characterMonitorService.GetRetainers(activeCharacter.CharacterId)
            .Where(retainer => retainerIds?.Contains(retainer.CharacterId) ??
                               (this.IsAutoUndercutEnabled(retainer) || this.IsAutoListingEnabled(retainer)))
            .OrderBy(retainer => retainer.DisplayOrder)
            .ToList();
        if (retainers.Count == 0)
        {
            return false;
        }

        var plan = retainers
            .Select(retainer => new RetainerRun(
                retainer,
                retainerIds != null || this.IsAutoUndercutEnabled(retainer),
                this.IsAutoListingEnabled(retainer)))
            .ToList();

        this.cancellationTokenSource?.Cancel();
        this.cancellationTokenSource?.Dispose();
        this.cancellationTokenSource = new CancellationTokenSource();
        this.IsRunning = true;
        this.pluginLog.Information(
            $"Automatic undercut: selected {plan.Count} retainer(s): {string.Join(", ", plan.Select(run => $"{run.Retainer.Name} [{run.Retainer.CharacterId}] (undercut={run.Undercut}, listing={run.Listing})"))}.");
        _ = this.RunAsync(plan, this.cancellationTokenSource.Token);
        return true;
    }

    /// <summary>
    /// Number of the active character's retainers the automation flow visits (auto-undercut or auto-listing ticked).
    /// </summary>
    public int CountAutoUndercutRetainers()
    {
        var activeCharacter = this.characterMonitorService.ActiveCharacter;
        if (!this.characterMonitorService.IsLoggedIn || activeCharacter == null)
        {
            return 0;
        }

        return this.characterMonitorService.GetRetainers(activeCharacter.CharacterId)
            .Count(retainer => this.IsAutoUndercutEnabled(retainer) || this.IsAutoListingEnabled(retainer));
    }

    public void Cancel()
    {
        this.cancellationTokenSource?.Cancel();
    }

    private bool IsAutoUndercutEnabled(Character retainer)
    {
        // Read the persisted configuration as the source of truth. This avoids
        // using a stale Character instance if the retainer list was refreshed
        // between checking the box and pressing Execute.
        return this.characterMonitorService.Characters.TryGetValue(retainer.CharacterId, out var current) &&
               current.AutoUndercut;
    }

    private bool IsAutoListingEnabled(Character retainer)
    {
        var template = this.configuration.GetRetainerSaleTemplate(retainer.CharacterId);
        return template is { AutoListing: true } && template.Items.Any(item => item.ItemId != 0);
    }

    private async Task RunAsync(IReadOnlyList<RetainerRun> plan, CancellationToken cancellationToken)
    {
        var completed = false;
        this.Started?.Invoke();
        try
        {
            if (!await this.EnsureRetainerListOpen(cancellationToken))
            {
                this.pluginLog.Warning(
                    "Automatic undercut: the retainer list is not open and no summoning bell in reach opened it.");
                return;
            }

            var missing = new List<(Character Recipient, List<(uint ItemId, bool IsHq, int Quantity)> Groups)>();
            foreach (var run in plan)
            {
                var retainer = run.Retainer;
                cancellationToken.ThrowIfCancellationRequested();
                this.pluginLog.Information($"Automatic undercut: opening retainer {retainer.Name}.");

                if (!await this.OpenRetainer(retainer, cancellationToken))
                {
                    this.pluginLog.Error($"Automatic undercut: unable to open retainer {retainer.Name}.");
                    await this.CloseRetainerWindows(cancellationToken);
                    continue;
                }

                await Task.Delay(400, cancellationToken);
                if (run.Undercut)
                {
                    await this.ProcessRetainer(retainer, cancellationToken);
                }

                if (run.Listing)
                {
                    var result = await this.ListTemplate(retainer, cancellationToken);
                    if (result.Missing.Count > 0)
                    {
                        missing.Add((retainer, result.Missing.ToList()));
                    }
                }

                await this.CloseRetainerWindows(cancellationToken);
                await Task.Delay(400, cancellationToken);
            }

            if (missing.Count > 0)
            {
                await this.TransferAndListMissing(missing, cancellationToken);
            }

            completed = true;
        }
        catch (OperationCanceledException)
        {
            this.pluginLog.Information("Automatic undercut cancelled.");
        }
        catch (Exception ex)
        {
            this.pluginLog.Error($"Automatic undercut failed: {ex}");
        }
        finally
        {
            this.IsRunning = false;
            this.Finished?.Invoke(completed);
        }
    }

    /// <summary>
    /// Makes sure RetainerList is open, interacting with a summoning bell in reach when it is not.
    /// </summary>
    private async Task<bool> EnsureRetainerListOpen(CancellationToken cancellationToken)
    {
        if (await this.IsAddonReady("RetainerList"))
        {
            return true;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await this.framework.RunOnFrameworkThread(this.InteractWithSummoningBell))
            {
                // No usable bell: keep waiting briefly in case the caller is opening it themselves.
                return await this.WaitForAddon("RetainerList", cancellationToken);
            }

            for (var wait = 0; wait < 50; wait++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await this.IsAddonReady("RetainerList"))
                {
                    // The rows are filled in a few frames after the window becomes visible.
                    await Task.Delay(500, cancellationToken);
                    return true;
                }

                await Task.Delay(100, cancellationToken);
            }

            this.pluginLog.Warning(
                $"Automatic undercut: the summoning bell did not open the retainer list (attempt {attempt + 1}/2).");
        }

        return false;
    }

    private bool InteractWithSummoningBell()
    {
        var player = this.objectTable.LocalPlayer;
        if (player == null ||
            this.condition[ConditionFlag.OccupiedSummoningBell] ||
            this.condition[ConditionFlag.OccupiedInQuestEvent] ||
            this.condition[ConditionFlag.OccupiedInEvent] ||
            this.condition[ConditionFlag.InCombat] ||
            this.condition[ConditionFlag.BetweenAreas] ||
            this.condition[ConditionFlag.Casting])
        {
            this.pluginLog.Information("Automatic undercut: the player is busy; not using a summoning bell.");
            return false;
        }

        IGameObject? bell = null;
        var bellDistance = float.MaxValue;
        foreach (var gameObject in this.objectTable)
        {
            if (!gameObject.IsTargetable || !IsSummoningBell(gameObject))
            {
                continue;
            }

            // Interaction ranges used by AutoRetainer: housing bells reach further than city/inn bells.
            var reach = gameObject.ObjectKind == ObjectKind.HousingEventObject ? 6.5f : 4.6f;
            var distance = Vector3.Distance(player.Position, gameObject.Position);
            if (distance <= reach && distance < bellDistance)
            {
                bell = gameObject;
                bellDistance = distance;
            }
        }

        if (bell == null)
        {
            this.pluginLog.Information("Automatic undercut: no summoning bell within reach.");
            return false;
        }

        unsafe
        {
            var targetSystem = TargetSystem.Instance();
            if (targetSystem == null)
            {
                return false;
            }

            var bellObject = (GameObjectStruct*)bell.Address;
            targetSystem->Target = bellObject;
            targetSystem->InteractWithObject(bellObject, false);
        }

        this.pluginLog.Information(
            $"Automatic undercut: interacting with the summoning bell {bellDistance:F1} yalms away.");
        return true;
    }

    private static bool IsSummoningBell(IGameObject gameObject)
    {
        return gameObject.ObjectKind switch
        {
            ObjectKind.EventObj => SummoningBellIds.Contains(gameObject.BaseId) ||
                                   SummoningBellNames.Contains(gameObject.Name.TextValue),
            ObjectKind.HousingEventObject => SummoningBellNames.Contains(gameObject.Name.TextValue),
            _ => false,
        };
    }

    private async Task<bool> OpenRetainer(Character retainer, CancellationToken cancellationToken)
    {
        // The RetainerList addon is briefly refreshing after the previous
        // retainer is closed.  Give the game time to finish that transition and
        // retry the internal callback instead of skipping the next retainer.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await this.WaitForAddon("RetainerList", cancellationToken))
            {
                await Task.Delay(250, cancellationToken);
                continue;
            }

            if (await this.SelectRetainer(retainer.CharacterId, retainer.DisplayOrder, cancellationToken) &&
                await this.WaitForSelectString(cancellationToken) &&
                await this.SelectSellInventory(cancellationToken) &&
                await this.WaitForAddon("RetainerSellList", cancellationToken))
            {
                return true;
            }

            this.pluginLog.Warning(
                $"Automatic undercut: retainer {retainer.Name} did not finish opening (attempt {attempt + 1}/3).");
            await this.CloseRetainerWindows(cancellationToken);
            await Task.Delay(350, cancellationToken);
        }

        return false;
    }

    /// <summary>
    /// Summons the retainer and stops at its menu; enough to move items in and out of its bag.
    /// </summary>
    private async Task<bool> OpenRetainerMenu(Character retainer, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await this.WaitForAddon("RetainerList", cancellationToken))
            {
                await Task.Delay(250, cancellationToken);
                continue;
            }

            if (await this.SelectRetainer(retainer.CharacterId, retainer.DisplayOrder, cancellationToken) &&
                await this.WaitForSelectString(cancellationToken))
            {
                return true;
            }

            this.pluginLog.Warning(
                $"Automatic listing: retainer {retainer.Name} did not finish opening (attempt {attempt + 1}/3).");
            await this.CloseRetainerWindows(cancellationToken);
            await Task.Delay(350, cancellationToken);
        }

        return false;
    }

    private async Task ProcessRetainer(Character retainer, CancellationToken cancellationToken)
    {
        List<SaleItem>? saleItems = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            saleItems = this.saleTrackerService.GetRetainerSales(retainer.CharacterId)?
                .Where(item => !item.IsEmpty())
                .OrderBy(item => item.MenuIndex)
                .ToList();
            if (saleItems is { Count: > 0 })
            {
                break;
            }

            await Task.Delay(100, cancellationToken);
        }

        if (saleItems == null || saleItems.Count == 0)
        {
            this.pluginLog.Information($"Automatic undercut: retainer {retainer.Name} has no listed items.");
            return;
        }

        var marketPrices = new Dictionary<(uint ItemId, bool IsHq), uint?>();
        for (var rowIndex = 0; rowIndex < saleItems.Count; rowIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var saleItem = saleItems[rowIndex];
            if (!await this.SelectListedItem(rowIndex, cancellationToken) ||
                !await this.WaitForAddon("ContextMenu", cancellationToken) ||
                !await this.SelectContextMenuItem(cancellationToken) ||
                !await this.WaitForAddon("RetainerSell", cancellationToken))
            {
                this.pluginLog.Information(
                    $"Automatic undercut: skipping listed item row {rowIndex}; no price-adjustment action is available.");
                continue;
            }

            var marketKey = (saleItem.ItemId, saleItem.IsHq);
            if (!marketPrices.TryGetValue(marketKey, out var recommendedPrice))
            {
                recommendedPrice = await this.QueryRecommendedPrice(saleItem, cancellationToken);
                marketPrices[marketKey] = recommendedPrice;
            }
            else
            {
                this.pluginLog.Verbose(
                    $"Automatic undercut: reusing market price for item {saleItem.ItemId} ({(saleItem.IsHq ? "HQ" : "NQ")}).");
            }
            if (recommendedPrice is { } price && price != saleItem.UnitPrice)
            {
                if (price > saleItem.UnitPrice &&
                    !this.raisePriceWhenLowestSetting.CurrentValue(this.configuration))
                {
                    this.pluginLog.Verbose(
                        $"Automatic undercut: keeping item {saleItem.ItemId} at {saleItem.UnitPrice}; upward repricing is disabled.");
                }
                else if (this.ExceedsMaximumPriceReduction(saleItem.UnitPrice, price))
                {
                    var reductionPercentage = (saleItem.UnitPrice - price) * 100m / saleItem.UnitPrice;
                    this.pluginLog.Information(
                        $"Automatic undercut: skipping item {saleItem.ItemId}; {saleItem.UnitPrice} -> {price} would reduce the price by {reductionPercentage:F2}%.");
                }
                else
                {
                    await this.SetRetainerSellPrice(price, cancellationToken);
                    this.pluginLog.Information($"Automatic undercut: {saleItem.ItemId} {saleItem.UnitPrice} -> {price}.");
                }
            }

            // Confirm even when no lower price exists, preserving the current listing price.
            await this.ClickRetainerSellCallback(0, cancellationToken);
            await this.WaitForAddon("RetainerSellList", cancellationToken);
            await Task.Delay(250, cancellationToken);
        }
    }

    private async Task<TemplateListingResult> ListTemplate(Character retainer, CancellationToken cancellationToken)
    {
        // Undercutting leaves the sell list in front; make sure no dialog
        // from it is still open before the inventory context menu is used.
        await this.CloseAddon("RetainerSell", cancellationToken);
        await this.CloseAddon("ItemSearchResult", cancellationToken);
        if (!await this.WaitForAddon("RetainerSellList", cancellationToken))
        {
            this.pluginLog.Warning($"Automatic listing: the sell list of {retainer.Name} is not open; skipping the template.");
            return TemplateListingResult.Empty;
        }

        this.pluginLog.Information($"Automatic listing: listing the sale template of {retainer.Name}.");
        var result = await this.autoListingService.Value.ListTemplateForAutomationAsync(retainer, cancellationToken);
        this.pluginLog.Information(
            $"Automatic listing: listed {result.Listed} group(s) on {retainer.Name}; {result.Missing.Count} group(s) had no stock in the player's or its own bag.");
        return result;
    }

    /// <summary>
    /// Fills template groups that had no stock when their retainer was visited from other retainers' bags: every
    /// retainer recorded as holding the item is opened and the stacks are moved into the player's bags, then each
    /// retainer still short of its template is reopened and lists them.
    /// </summary>
    private async Task TransferAndListMissing(
        List<(Character Recipient, List<(uint ItemId, bool IsHq, int Quantity)> Groups)> missing,
        CancellationToken cancellationToken)
    {
        var activeCharacter = this.characterMonitorService.ActiveCharacter;
        if (activeCharacter == null)
        {
            return;
        }

        var retainers = this.characterMonitorService.GetRetainers(activeCharacter.CharacterId)
            .OrderBy(retainer => retainer.DisplayOrder)
            .ToList();
        var transferPlan = await this.autoListingService.Value.PlanTransfersAsync(missing, retainers);
        if (transferPlan.Recipients.Count == 0)
        {
            this.pluginLog.Information(
                "Automatic listing: no other retainer is known to hold the missing template items (a retainer's bag is only known after it has been opened once).");
            return;
        }

        var moved = 0;
        foreach (var transfer in transferPlan.Transfers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.pluginLog.Information(
                $"Automatic listing: opening {transfer.Donor.Name} to take out {transfer.Stacks.Count} stack(s) for other retainers.");
            if (!await this.OpenRetainerMenu(transfer.Donor, cancellationToken))
            {
                this.pluginLog.Error($"Automatic listing: unable to open retainer {transfer.Donor.Name}.");
                await this.CloseRetainerWindows(cancellationToken);
                continue;
            }

            await Task.Delay(400, cancellationToken);
            moved += await this.autoListingService.Value.WithdrawForTransferAsync(transfer, cancellationToken);
            await this.CloseRetainerWindows(cancellationToken);
            await Task.Delay(400, cancellationToken);
        }

        if (moved == 0 && transferPlan.Transfers.Count > 0)
        {
            this.pluginLog.Warning("Automatic listing: nothing could be taken out of the other retainers' bags.");
            return;
        }

        foreach (var (recipient, _) in missing)
        {
            if (!transferPlan.Recipients.Contains(recipient.CharacterId))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            this.pluginLog.Information($"Automatic listing: reopening {recipient.Name} to list the fetched items.");
            if (!await this.OpenRetainer(recipient, cancellationToken))
            {
                this.pluginLog.Error($"Automatic listing: unable to reopen retainer {recipient.Name}.");
                await this.CloseRetainerWindows(cancellationToken);
                continue;
            }

            await Task.Delay(400, cancellationToken);
            await this.ListTemplate(recipient, cancellationToken);
            await this.CloseRetainerWindows(cancellationToken);
            await Task.Delay(400, cancellationToken);
        }
    }

    private bool ExceedsMaximumPriceReduction(uint currentPrice, uint recommendedPrice)
    {
        if (recommendedPrice >= currentPrice || currentPrice == 0)
        {
            return false;
        }

        var maximumPercentage = Math.Clamp(
            this.maximumAutoUndercutPercentageSetting.CurrentValue(this.configuration),
            0,
            100);
        var reduction = currentPrice - recommendedPrice;
        return (ulong)reduction * 100 > (ulong)currentPrice * (uint)maximumPercentage;
    }

    private async Task<uint?> QueryRecommendedPrice(SaleItem saleItem, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref this.marketBoardRetryRequested, 0);
            Interlocked.Exchange(ref this.lastProcessedMarketItemId, -1);

            // ComparePrices is the game's "view current market price" action.
            await this.ClickRetainerSellCallback(4, cancellationToken);
            await Task.Delay(650, cancellationToken);

            uint? result = null;
            var comparePricesRetried = false;
            var offeringsProcessed = false;

            // Busy items stream their listings across several packets and the
            // market price cache is only written after the full batch arrives,
            // so this has to wait for the processed signal instead of sampling
            // the cache for a second or two.
            for (var wait = 0; wait < 100; wait++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref this.marketBoardRetryRequested) != 0)
                {
                    break;
                }

                offeringsProcessed = Interlocked.Read(ref this.lastProcessedMarketItemId) == saleItem.ItemId;
                if (offeringsProcessed)
                {
                    result = this.undercutService.GetRecommendedUnitPrice(
                        saleItem.WorldId,
                        saleItem.ItemId,
                        saleItem.IsHq,
                        1,
                        false)?.Amount;
                    break;
                }

                // The compare-prices callback can be dropped while RetainerSell
                // is still refreshing; issue it once more if the results window
                // never opened.
                if (!comparePricesRetried && wait == 20 && !await this.IsAddonReady("ItemSearchResult"))
                {
                    comparePricesRetried = true;
                    this.pluginLog.Warning(
                        $"Automatic undercut: the compare-prices window did not open for item {saleItem.ItemId}; clicking compare prices again.");
                    await this.ClickRetainerSellCallback(4, cancellationToken);
                }

                await Task.Delay(100, cancellationToken);
            }

            if (Volatile.Read(ref this.marketBoardRetryRequested) != 0 && attempt < 2)
            {
                this.pluginLog.Warning(
                    "Automatic undercut: market board asked to retry later; closing result window and retrying in 2 seconds.");
                await this.CloseAddon("ItemSearchResult", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }

            if (!offeringsProcessed)
            {
                this.pluginLog.Warning(
                    $"Automatic undercut: no market board data arrived for item {saleItem.ItemId} within 10 seconds; falling back to the cached price.");
            }

            await this.CloseAddon("ItemSearchResult", cancellationToken);
            return result ?? this.undercutService.GetRecommendedUnitPrice(
                saleItem.WorldId,
                saleItem.ItemId,
                saleItem.IsHq,
                1,
                false)?.Amount;
        }

        return null;
    }

    private void OnMarketOfferingsProcessed(uint worldId, uint itemId)
    {
        if (this.IsRunning)
        {
            Interlocked.Exchange(ref this.lastProcessedMarketItemId, itemId);
        }
    }

    private void MarketBoardItemRequestReceived(MarketBoardItemRequest request)
    {
        if (this.IsRunning && request.Status == MarketPriceUpdaterService.RateLimitedStatus)
        {
            Interlocked.Exchange(ref this.marketBoardRetryRequested, 1);
        }
    }

    private Task<bool> SelectRetainer(ulong retainerId, byte fallbackDisplayOrder, CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("RetainerList");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AtkUnitBase*)pointer.Address;
                if (!this.IsReady(addon))
                {
                    return false;
                }

                var displayOrder = -1;
                var retainerManager = RetainerManager.Instance();
                if (retainerManager != null && retainerManager->IsReady)
                {
                    // FireCallback expects the visible/sorted row index. Do
                    // not invert RetainerManager.DisplayOrder here: the
                    // manager's GetRetainerBySortedIndex already performs the
                    // required mapping from visible row to backing slot.
                    for (uint index = 0; index < 10; index++)
                    {
                        var current = retainerManager->GetRetainerBySortedIndex(index);
                        if (current == null || current->RetainerId != retainerId)
                        {
                            continue;
                        }

                        displayOrder = (int)index;
                        break;
                    }
                }

                // RetainerList can become visible a few frames before the
                // manager's Retainers span is repopulated. In that window the
                // persisted display order is still the valid callback index.
                if (displayOrder < 0)
                {
                    displayOrder = fallbackDisplayOrder;
                    this.pluginLog.Verbose(
                        $"Automatic undercut: retainer {retainerId} is not populated yet; using cached display order {displayOrder}.");
                }

                var values = stackalloc AtkValue[4];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 2 };
                values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)displayOrder };
                values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[3] = new AtkValue { Type = AtkValueType.Int, Int = 0 };

                // FireCallback's boolean result is not a reliable success indicator for this addon;
                // the game often returns false even though the retainer selection was accepted.
                addon->FireCallback(4, values, false);
                return true;
            }
        });
    }

    private Task<bool> SelectSellInventory(CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("SelectString");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AddonSelectString*)pointer.Address;
                if (!this.IsReady(&addon->AtkUnitBase) || addon->PopupMenu.List == null)
                {
                    return false;
                }

                var selectedIndex = -1;
                for (var index = 0; index < addon->PopupMenu.List->ListLength; index++)
                {
                    try
                    {
                        var text = addon->PopupMenu.List->GetItemLabel(index).ToString();
                        if (text.Contains("出售（玩家所持物品）", StringComparison.Ordinal) ||
                            text.Contains("出售（玩家所持物品", StringComparison.Ordinal) ||
                            text.Contains("Sell items in your inventory", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("Sell (Items in your inventory", StringComparison.OrdinalIgnoreCase))
                        {
                            selectedIndex = index;
                            break;
                        }
                    }
                    catch
                    {
                        // UI text nodes can be invalid while SelectString is refreshing.
                    }
                }

                // This is the current fallback row for the standard retainer menu.
                selectedIndex = selectedIndex < 0 ? 2 : selectedIndex;
                var value = new AtkValue { Type = AtkValueType.Int, Int = selectedIndex };
                addon->AtkUnitBase.FireCallback(1, &value, false);
                return true;
            }
        });
    }

    private async Task<bool> WaitForSelectString(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await this.IsAddonReady("SelectString"))
            {
                return true;
            }

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    private Task<bool> IsAddonReady(string addonName)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName(addonName);
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                return this.IsReady((AtkUnitBase*)pointer.Address);
            }
        });
    }

    private Task<bool> IsAnyAddonReady(string addonName)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            for (var addonIndex = 1; addonIndex <= 10; addonIndex++)
            {
                var pointer = this.gameGui.GetAddonByName(addonName, addonIndex);
                if (pointer == IntPtr.Zero)
                {
                    continue;
                }

                unsafe
                {
                    if (this.IsReady((AtkUnitBase*)pointer.Address))
                    {
                        return true;
                    }
                }
            }

            return false;
        });
    }

    private unsafe void OnTalkUpdated(AddonEvent type, AddonArgs args)
    {
        if (!this.IsRunning)
        {
            return;
        }

        var addon = (AtkUnitBase*)args.Addon.Address;
        if (this.IsReady(addon))
        {
            ClickTalk(addon);
        }
    }

    /// <summary>
    /// Sends the same internal event sequence used by TextAdvance's
    /// AddonMaster.Talk.Click().  This never moves the user's OS cursor or
    /// generates keyboard input.
    /// </summary>
    private static unsafe void ClickTalk(AtkUnitBase* addon)
    {
        var stage = AtkStage.Instance();
        if (stage == null)
        {
            return;
        }

        var atkEvent = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target = &stage->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        var eventData = default(AtkEventData);
        addon->ReceiveEvent((AtkEventType)3, 0, &atkEvent, &eventData);
        addon->ReceiveEvent((AtkEventType)9, 0, &atkEvent, &eventData);
        addon->ReceiveEvent((AtkEventType)4, 0, &atkEvent, &eventData);
    }

    private Task<bool> SelectListedItem(int rowIndex, CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("RetainerSellList");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AtkUnitBase*)pointer.Address;
                if (!this.IsReady(addon))
                {
                    return false;
                }

                var values = stackalloc AtkValue[3];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = rowIndex };
                values[2] = new AtkValue { Type = AtkValueType.Int, Int = 1 };
                addon->FireCallback(3, values, true);
                return true;
            }
        });
    }

    private Task<bool> SelectContextMenuItem(CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("ContextMenu");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AddonContextMenu*)pointer.Address;
                if (!this.IsReady(&addon->AtkUnitBase))
                {
                    return false;
                }

                var list = addon->GetComponentListById(2);
                if (list == null)
                {
                    return false;
                }

                var selectedIndex = -1;
                for (var index = 0; index < list->ListLength; index++)
                {
                    try
                    {
                        var text = list->GetItemLabel(index).ToString();
                        if (text.Contains("修改价格", StringComparison.Ordinal) ||
                            text.Contains("调整价格", StringComparison.Ordinal) ||
                            text.Contains("Adjust Price", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("Change Price", StringComparison.OrdinalIgnoreCase))
                        {
                            selectedIndex = index;
                            break;
                        }
                    }
                    catch
                    {
                        // Context menu text can be invalid while the menu is
                        // being rebuilt; skip that entry safely.
                    }
                }

                if (selectedIndex < 0)
                {
                    // Mannequin listings and other non-retainer entries do not
                    // expose an adjust-price action. Close the menu and let the
                    // caller continue with the next listing.
                    addon->AtkUnitBase.Close(true);
                    return false;
                }

                var values = stackalloc AtkValue[3];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = selectedIndex };
                values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->FireCallback(3, values, true);
                return true;
            }
        });
    }

    private Task<bool> ClickRetainerSellCallback(int callbackIndex, CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("RetainerSell");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AddonRetainerSell*)pointer.Address;
                if (!this.IsReady(&addon->AtkUnitBase))
                {
                    return false;
                }

                var value = new AtkValue { Type = AtkValueType.Int, Int = callbackIndex };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        });
    }

    private Task<bool> SetRetainerSellPrice(uint price, CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName("RetainerSell");
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AddonRetainerSell*)pointer.Address;
                if (!this.IsReady(&addon->AtkUnitBase) || addon->AskingPrice == null)
                {
                    return false;
                }

                addon->AskingPrice->SetValue((int)price);
                return true;
            }
        });
    }

    private async Task<bool> WaitForAddon(string addonName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await this.framework.RunOnFrameworkThread(() =>
                {
                    var pointer = this.gameGui.GetAddonByName(addonName);
                    if (pointer == IntPtr.Zero)
                    {
                        return false;
                    }

                    unsafe
                    {
                        return this.IsReady((AtkUnitBase*)pointer.Address);
                    }
                }))
            {
                return true;
            }

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    private Task<bool> CloseAddon(string addonName, CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var pointer = this.gameGui.GetAddonByName(addonName);
            if (pointer == IntPtr.Zero)
            {
                return false;
            }

            unsafe
            {
                var addon = (AtkUnitBase*)pointer.Address;
                return this.IsReady(addon) && addon->Close(true);
            }
        });
    }

    private async Task CloseAllAddons(string addonName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var closed = await this.CloseAddon(addonName, cancellationToken);
            if (!closed && !await this.IsAnyAddonReady(addonName))
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task CloseRetainerWindows(CancellationToken cancellationToken)
    {
        await this.CloseAddon("RetainerSell", cancellationToken);
        await this.CloseAddon("ItemSearchResult", cancellationToken);
        await this.CloseAddon("RetainerSellList", cancellationToken);
        await Task.Delay(250, cancellationToken);

        // Do not simply close SelectString here.  The retainer interaction
        // menu must receive the internal "return retainer" callback first;
        // otherwise the game remains in the current retainer's menu and the
        // next RetainerList selection can target the wrong state.
        var returnedRetainerMenu = false;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await this.ReturnRetainer(cancellationToken))
            {
                returnedRetainerMenu = true;
                await Task.Delay(150, cancellationToken);
                continue;
            }

            // Once every SelectString instance is gone, the game should have
            // returned to RetainerList.  Check this only after attempting to
            // drain all menus, since multiple stale SelectString instances
            // can otherwise leave one visible behind the current menu.
            if (returnedRetainerMenu &&
                !await this.IsAnyAddonReady("SelectString") &&
                await this.WaitForAddon("RetainerList", cancellationToken))
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }

        // Fallback for an already-closed/refreshing menu or an unexpected UI
        // state.  This keeps cancellation and recovery paths from leaving a
        // stale SelectString addon visible.
        await this.CloseAllAddons("SelectString", cancellationToken);
    }

    private Task<bool> ReturnRetainer(CancellationToken cancellationToken)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            // GetAddonByName without an index only returns the first instance.
            // If a previous callback left a SelectString alive, the game can
            // have several visible menus at once.  Drain one matching menu at
            // a time and re-query on the next iteration so no stale pointer is
            // retained after FireCallback changes the UI.
            for (var addonIndex = 1; addonIndex <= 10; addonIndex++)
            {
                var pointer = this.gameGui.GetAddonByName("SelectString", addonIndex);
                if (pointer == IntPtr.Zero)
                {
                    continue;
                }

                unsafe
                {
                    var addon = (AddonSelectString*)pointer.Address;
                    if (!this.IsReady(&addon->AtkUnitBase) || addon->PopupMenu.List == null)
                    {
                        continue;
                    }

                    var selectedIndex = -1;
                    for (var index = 0; index < addon->PopupMenu.List->ListLength; index++)
                    {
                        try
                        {
                            var text = addon->PopupMenu.List->GetItemLabel(index).ToString();
                            if (text.Contains("让雇员返回", StringComparison.Ordinal) ||
                                text.Contains("Send retainer home", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Have retainer return", StringComparison.OrdinalIgnoreCase) ||
                                text.Contains("Return retainer", StringComparison.OrdinalIgnoreCase))
                            {
                                selectedIndex = index;
                                break;
                            }
                        }
                        catch
                        {
                            // SelectString text nodes can be invalid while the
                            // menu is being rebuilt; skip that entry safely.
                        }
                    }

                    if (selectedIndex < 0)
                    {
                        continue;
                    }

                    var value = new AtkValue { Type = AtkValueType.Int, Int = selectedIndex };
                    // SelectString's option callback is callback 1 (the same
                    // callback used for selecting "Sell items in your inventory").
                    addon->AtkUnitBase.FireCallback(1, &value, true);
                    this.pluginLog.Verbose(
                        $"Automatic undercut: selected return-retainer entry at SelectString instance {addonIndex}, index {selectedIndex}.");
                    return true;
                }
            }

            return false;
        });
    }

    private unsafe bool IsReady(AtkUnitBase* addon)
    {
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    private sealed record RetainerRun(Character Retainer, bool Undercut, bool Listing);
}
