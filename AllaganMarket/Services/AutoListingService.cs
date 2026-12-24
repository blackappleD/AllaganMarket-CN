using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AllaganMarket.GameInterop;
using AllaganMarket.Models;
using AllaganMarket.Services.Interfaces;

using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

using Lumina.Excel;
using Lumina.Excel.Sheets;

using Microsoft.Extensions.Hosting;

namespace AllaganMarket.Services;

/// <summary>
/// Lists inventory stacks on the retainer market in bulk through addon
/// callbacks, mirroring the manual "right click -> Put Up for Sale -> set
/// price -> confirm" flow. No OS mouse or keyboard input is generated.
/// </summary>
public sealed class AutoListingService : IHostedService, IDisposable
{
    private const int MaxMarketSlots = 20;

    private enum StackListResult
    {
        Listed,
        MarketClosed,
        NoFreeSlot,
        NoInventoryStack,
        ContextMenuFailed,
        NoSellEntry,
        SellWindowFailed,
        NoPrice,
        PriceFailed,
        QuantityFailed,
        QuantityMismatch,
        ConfirmFailed,
        InventoryFull,
        WithdrawFailed,
    }

    private enum WithdrawResult
    {
        Moved,
        NotFound,
        InventoryFull,
        Failed,
    }

    private static readonly InventoryType[] PlayerInventoryTypes =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    // The player inventory addon variants; whichever is ready owns the
    // programmatic context menu so the game shows the retainer sell entries.
    private static readonly string[] InventoryAddonNames =
    [
        "InventoryExpansion",
        "InventoryLarge",
        "Inventory",
    ];

    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IPluginLog pluginLog;
    private readonly ICharacterMonitorService characterMonitorService;
    private readonly IInventoryService inventoryService;
    private readonly MarketPriceUpdaterService marketPriceUpdaterService;
    private readonly UndercutService undercutService;
    private readonly AutoUndercutService autoUndercutService;
    private readonly MannequinRestockService mannequinRestockService;
    private readonly IAtkOrderService atkOrderService;
    private readonly RetainerInventoryCacheService retainerInventoryCacheService;
    private readonly Configuration configuration;
    private readonly ExcelSheet<Item> itemSheet;

    private CancellationTokenSource? cancellationTokenSource;
    private int templateListingActive;
    private int marketBoardRetryRequested;
    private long lastProcessedMarketItemId = -1;

    public AutoListingService(
        IFramework framework,
        IGameGui gameGui,
        IPluginLog pluginLog,
        ICharacterMonitorService characterMonitorService,
        IInventoryService inventoryService,
        MarketPriceUpdaterService marketPriceUpdaterService,
        UndercutService undercutService,
        AutoUndercutService autoUndercutService,
        MannequinRestockService mannequinRestockService,
        IAtkOrderService atkOrderService,
        RetainerInventoryCacheService retainerInventoryCacheService,
        Configuration configuration,
        ExcelSheet<Item> itemSheet)
    {
        this.framework = framework;
        this.gameGui = gameGui;
        this.pluginLog = pluginLog;
        this.characterMonitorService = characterMonitorService;
        this.inventoryService = inventoryService;
        this.marketPriceUpdaterService = marketPriceUpdaterService;
        this.undercutService = undercutService;
        this.autoUndercutService = autoUndercutService;
        this.mannequinRestockService = mannequinRestockService;
        this.atkOrderService = atkOrderService;
        this.retainerInventoryCacheService = retainerInventoryCacheService;
        this.configuration = configuration;
        this.itemSheet = itemSheet;
    }

    public bool IsRunning { get; private set; }

    public string StatusMessage { get; private set; } = string.Empty;

    private bool IsListingActive => this.IsRunning || Volatile.Read(ref this.templateListingActive) != 0;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        this.marketPriceUpdaterService.MarketBoardItemRequestReceived += this.MarketBoardItemRequestReceived;
        this.undercutService.MarketOfferingsProcessed += this.OnMarketOfferingsProcessed;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        this.cancellationTokenSource?.Cancel();
        this.marketPriceUpdaterService.MarketBoardItemRequestReceived -= this.MarketBoardItemRequestReceived;
        this.undercutService.MarketOfferingsProcessed -= this.OnMarketOfferingsProcessed;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        this.cancellationTokenSource?.Cancel();
        this.cancellationTokenSource?.Dispose();
    }

    /// <summary>
    /// Starts batch listing.
    /// </summary>
    /// <param name="quantityPerStack">Units per listing; 0 lists whole inventory stacks.</param>
    public void Start(uint itemId, bool isHq, int stackCount, int quantityPerStack, bool refreshMarketPrice)
    {
        if (this.IsRunning || !this.CheckNoOtherAutomation())
        {
            return;
        }

        var activeRetainer = this.characterMonitorService.ActiveRetainer;
        if (activeRetainer == null)
        {
            this.StatusMessage = "请先打开雇员的出售品列表。";
            return;
        }

        stackCount = Math.Clamp(stackCount, 1, MaxMarketSlots);
        quantityPerStack = quantityPerStack <= 0 ? 0 : this.ClampQuantity(itemId, quantityPerStack);
        this.BeginRun(quantityPerStack > 0 ? $"开始批量上架：{stackCount} 组，每组 {quantityPerStack} 个。" : $"开始批量上架：{stackCount} 组。");
        this.pluginLog.Information(
            $"Batch listing: item {itemId} ({(isHq ? "HQ" : "NQ")}), {stackCount} stack(s), quantity={quantityPerStack}, refreshMarketPrice={refreshMarketPrice}.");
        _ = this.RunAsync(activeRetainer.WorldId, itemId, isHq, stackCount, quantityPerStack, refreshMarketPrice, this.cancellationTokenSource!.Token);
    }

    /// <summary>
    /// Lists the active retainer's sale template from the open sell list.
    /// </summary>
    public void StartTemplate()
    {
        if (this.IsRunning || !this.CheckNoOtherAutomation())
        {
            return;
        }

        var activeRetainer = this.characterMonitorService.ActiveRetainer;
        if (activeRetainer == null)
        {
            this.StatusMessage = "请先打开雇员的出售品列表。";
            return;
        }

        this.BeginRun($"开始按模板上架：{activeRetainer.Name}。");
        _ = this.RunTemplateAsync(activeRetainer, this.cancellationTokenSource!.Token);
    }

    /// <summary>
    /// Lists the retainer's sale template while its sell list is open. Used by the automation flow after
    /// repricing; the caller owns the run, so <see cref="IsRunning"/> is left untouched.
    /// </summary>
    /// <returns>The groups listed and the groups that had no stock in the player's or this retainer's bag.</returns>
    public async Task<TemplateListingResult> ListTemplateForAutomationAsync(Character retainer, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref this.templateListingActive, 1);
        try
        {
            return await this.ListTemplateCoreAsync(retainer, cancellationToken);
        }
        finally
        {
            Interlocked.Exchange(ref this.templateListingActive, 0);
        }
    }

    public void StartRetractAll(bool returnToRetainer, int count)
    {
        if (this.IsRunning || !this.CheckNoOtherAutomation())
        {
            return;
        }

        if (this.characterMonitorService.ActiveRetainer == null)
        {
            this.StatusMessage = "请先打开雇员的出售品列表。";
            return;
        }

        count = Math.Clamp(count, 1, MaxMarketSlots);
        this.BeginRun(returnToRetainer ? $"开始批量收回给雇员：{count} 件。" : $"开始批量收回给自己：{count} 件。");
        this.pluginLog.Information($"Batch retract: returnToRetainer={returnToRetainer}, count={count}.");
        _ = this.RunRetractAsync(returnToRetainer, count, this.cancellationTokenSource!.Token);
    }

    public void StartRetractItem(uint itemId, bool isHq, bool returnToRetainer, int count)
    {
        if (this.IsRunning || !this.CheckNoOtherAutomation())
        {
            return;
        }

        if (this.characterMonitorService.ActiveRetainer == null)
        {
            this.StatusMessage = "请先打开雇员的出售品列表。";
            return;
        }

        count = Math.Clamp(count, 1, MaxMarketSlots);
        this.BeginRun($"开始批量撤回目标商品：{count} 组。");
        this.pluginLog.Information(
            $"Batch retract item: item {itemId} ({(isHq ? "HQ" : "NQ")}), returnToRetainer={returnToRetainer}, count={count}.");
        _ = this.RunRetractItemAsync(itemId, isHq, returnToRetainer, count, this.cancellationTokenSource!.Token);
    }

    public void Cancel()
    {
        this.cancellationTokenSource?.Cancel();
    }

    // The auto-undercut and mannequin flows drive the same RetainerSell and
    // ContextMenu addons; two loops firing callbacks at once would race.
    private bool CheckNoOtherAutomation()
    {
        if (this.autoUndercutService.IsRunning)
        {
            this.StatusMessage = "自动压价正在运行，请等待其完成。";
            return false;
        }

        if (this.mannequinRestockService.IsRestocking)
        {
            this.StatusMessage = "人偶补货正在运行，请等待其完成。";
            return false;
        }

        return true;
    }

    private void BeginRun(string statusMessage)
    {
        this.cancellationTokenSource?.Cancel();
        this.cancellationTokenSource?.Dispose();
        this.cancellationTokenSource = new CancellationTokenSource();
        this.IsRunning = true;
        this.StatusMessage = statusMessage;
    }

    private async Task RunAsync(
        uint worldId,
        uint itemId,
        bool isHq,
        int stackCount,
        int quantityPerStack,
        bool refreshMarketPrice,
        CancellationToken cancellationToken)
    {
        var listed = 0;
        try
        {
            uint? unitPrice = null;
            for (var index = 0; index < stackCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (result, usedPrice) = await this.ListStackAsync(
                    worldId,
                    itemId,
                    isHq,
                    quantityPerStack,
                    unitPrice,
                    refreshMarketPrice,
                    cancellationToken);
                if (result != StackListResult.Listed)
                {
                    this.StatusMessage = DescribeStopReason(result, quantityPerStack) + $"（已上架 {listed}/{stackCount} 组）。";
                    return;
                }

                unitPrice = usedPrice;
                listed++;
                this.StatusMessage = $"已上架 {listed}/{stackCount} 组，单价 {unitPrice}。";
                this.pluginLog.Information($"Batch listing: listed stack {listed}/{stackCount} of item {itemId} at {unitPrice}.");
                await Task.Delay(400, cancellationToken);
            }

            this.StatusMessage = $"批量上架完成：{listed}/{stackCount} 组。";
        }
        catch (OperationCanceledException)
        {
            this.StatusMessage = $"批量上架已取消（已上架 {listed} 组）。";
            this.pluginLog.Information("Batch listing cancelled.");
        }
        catch (Exception ex)
        {
            this.StatusMessage = $"批量上架失败（已上架 {listed} 组），请查看日志。";
            this.pluginLog.Error($"Batch listing failed: {ex}");
        }
        finally
        {
            this.IsRunning = false;
        }
    }

    private async Task RunTemplateAsync(Character retainer, CancellationToken cancellationToken)
    {
        try
        {
            await this.ListTemplateCoreAsync(retainer, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            this.StatusMessage = "按模板上架已取消。";
            this.pluginLog.Information("Template listing cancelled.");
        }
        catch (Exception ex)
        {
            this.StatusMessage = "按模板上架失败，请查看日志。";
            this.pluginLog.Error($"Template listing failed: {ex}");
        }
        finally
        {
            this.IsRunning = false;
        }
    }

    /// <summary>
    /// Tops the open retainer's market up to its sale template. Listings already on the market with the
    /// same item, quality and quantity count towards the template, so only the missing groups are listed.
    /// Stacks come from the player's bags first, then from the open retainer's own bag.
    /// </summary>
    /// <returns>The groups listed and the groups (at most the free market slots) left without stock.</returns>
    private async Task<TemplateListingResult> ListTemplateCoreAsync(Character retainer, CancellationToken cancellationToken)
    {
        var template = this.configuration.GetRetainerSaleTemplate(retainer.CharacterId);
        var rows = template?.Items
                           .Where(row => row.ItemId != 0)
                           .Select(row => (row.ItemId, row.IsHq, Quantity: this.ClampQuantity(row.ItemId, row.Quantity)))
                           .ToList() ?? [];
        if (rows.Count == 0)
        {
            this.StatusMessage = $"雇员 {retainer.Name} 的销售模板为空，跳过上架。";
            this.pluginLog.Information($"Template listing: retainer {retainer.Name} has an empty template.");
            return TemplateListingResult.Empty;
        }

        if (!await this.WaitForAddon("RetainerSellList", cancellationToken, 30))
        {
            this.StatusMessage = "出售品列表未打开，无法按模板上架。";
            return TemplateListingResult.Empty;
        }

        // Give the market container a moment to reflect the repricing that just ran.
        await Task.Delay(300, cancellationToken);
        var listedCounts = await this.GetMarketListingCounts();
        var pending = new List<(uint ItemId, bool IsHq, int Quantity)>();
        foreach (var row in rows)
        {
            var key = (row.ItemId, row.IsHq, row.Quantity);
            if (listedCounts.TryGetValue(key, out var count) && count > 0)
            {
                listedCounts[key] = count - 1;
                continue;
            }

            pending.Add(row);
        }

        if (pending.Count == 0)
        {
            this.StatusMessage = $"雇员 {retainer.Name} 的模板商品均已在售，无需上架。";
            this.pluginLog.Information($"Template listing: retainer {retainer.Name} already matches its template.");
            return TemplateListingResult.Empty;
        }

        this.pluginLog.Information(
            $"Template listing: retainer {retainer.Name} needs {pending.Count}/{rows.Count} group(s).");

        var listed = 0;
        var skipped = 0;
        var prices = new Dictionary<(uint ItemId, bool IsHq), uint>();
        var unavailable = new HashSet<(uint ItemId, bool IsHq, int Quantity)>();
        var noPrice = new HashSet<(uint ItemId, bool IsHq)>();
        var missing = new List<(uint ItemId, bool IsHq, int Quantity)>();
        var withdrawFailed = new HashSet<(uint ItemId, bool IsHq, int Quantity)>();
        var inventoryFull = false;
        foreach (var group in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var priceKey = (group.ItemId, group.IsHq);
            if (unavailable.Contains(group))
            {
                skipped++;
                missing.Add(group);
                continue;
            }

            if (noPrice.Contains(priceKey) || withdrawFailed.Contains(group) || inventoryFull)
            {
                skipped++;
                continue;
            }

            uint? cachedPrice = prices.TryGetValue(priceKey, out var price) ? price : null;
            this.StatusMessage = $"按模板上架 {retainer.Name}：{listed + skipped + 1}/{pending.Count} 组……";
            var (result, usedPrice) = await this.ListStackAsync(
                retainer.WorldId,
                group.ItemId,
                group.IsHq,
                group.Quantity,
                cachedPrice,
                true,
                cancellationToken);

            switch (result)
            {
                case StackListResult.Listed:
                    listed++;
                    if (usedPrice != null)
                    {
                        prices[priceKey] = usedPrice.Value;
                    }

                    this.pluginLog.Information(
                        $"Template listing: listed item {group.ItemId} x{group.Quantity} at {usedPrice} on {retainer.Name}.");
                    await Task.Delay(400, cancellationToken);
                    break;
                case StackListResult.NoInventoryStack:
                    skipped++;
                    unavailable.Add(group);
                    missing.Add(group);
                    this.pluginLog.Information(
                        $"Template listing: no stack of item {group.ItemId} ({(group.IsHq ? "HQ" : "NQ")}) with at least {group.Quantity} in the player's or {retainer.Name}'s bag; skipping.");
                    break;
                case StackListResult.InventoryFull:
                    // Only groups that need a stack from the retainer's bag are affected; the rest can still be
                    // listed from what is already in the player's bags, but every later withdrawal would fail too.
                    skipped++;
                    inventoryFull = true;
                    this.pluginLog.Warning(
                        $"Template listing: the player's bags are full; cannot take item {group.ItemId} out of {retainer.Name}'s bag.");
                    break;
                case StackListResult.WithdrawFailed:
                    skipped++;
                    withdrawFailed.Add(group);
                    this.pluginLog.Warning(
                        $"Template listing: taking item {group.ItemId} out of {retainer.Name}'s bag did not take effect; skipping.");
                    break;
                case StackListResult.NoPrice:
                    skipped++;
                    noPrice.Add(priceKey);
                    this.pluginLog.Warning($"Template listing: no price for item {group.ItemId}; skipping.");
                    break;
                default:
                    this.StatusMessage = $"按模板上架 {retainer.Name} 中止：" + DescribeStopReason(result, group.Quantity) +
                                         $"（已上架 {listed} 组）。";
                    this.pluginLog.Warning($"Template listing: stopped on {retainer.Name} with {result}.");
                    return new TemplateListingResult(listed, []);
            }
        }

        this.StatusMessage = skipped == 0
            ? $"按模板上架 {retainer.Name} 完成：上架 {listed} 组。"
            : $"按模板上架 {retainer.Name} 完成：上架 {listed} 组，{skipped} 组因背包和雇员背包缺货、背包已满或无价格跳过。";

        // Only as many groups as there are free market slots can still be filled from other retainers.
        var freeSlots = await this.CountFreeMarketSlots();
        return new TemplateListingResult(listed, missing.Take(freeSlots).ToList());
    }

    /// <summary>
    /// Lists one inventory stack (or part of it) through the context menu and the RetainerSell dialog.
    /// </summary>
    /// <param name="quantity">Units per listing; 0 or less lists the whole stack.</param>
    /// <param name="unitPrice">Price to use; null queries or reads the recommended price.</param>
    private async Task<(StackListResult Result, uint? UnitPrice)> ListStackAsync(
        uint worldId,
        uint itemId,
        bool isHq,
        int quantity,
        uint? unitPrice,
        bool refreshMarketPrice,
        CancellationToken cancellationToken)
    {
        if (!await this.WaitForAddon("RetainerSellList", cancellationToken, 10))
        {
            return (StackListResult.MarketClosed, unitPrice);
        }

        if (!await this.HasFreeMarketSlot())
        {
            return (StackListResult.NoFreeSlot, unitPrice);
        }

        var inventorySlot = await this.FindInventoryStack(itemId, isHq, quantity);
        if (inventorySlot == null)
        {
            // Not in the player's bags: take a stack out of the open retainer's own bag, then list it from the
            // player's bags like any other stack.
            switch (await this.WithdrawFromActiveRetainerAsync(itemId, isHq, quantity, cancellationToken))
            {
                case WithdrawResult.Moved:
                    inventorySlot = await this.FindInventoryStack(itemId, isHq, quantity);
                    break;
                case WithdrawResult.InventoryFull:
                    return (StackListResult.InventoryFull, unitPrice);
                case WithdrawResult.Failed:
                    return (StackListResult.WithdrawFailed, unitPrice);
            }

            if (inventorySlot == null)
            {
                return (StackListResult.NoInventoryStack, unitPrice);
            }
        }

        if (!await this.OpenInventoryContextMenu(inventorySlot.Value.Type, inventorySlot.Value.Slot) ||
            !await this.WaitForAddon("ContextMenu", cancellationToken, 20))
        {
            return (StackListResult.ContextMenuFailed, unitPrice);
        }

        if (!await this.SelectPutUpForSale())
        {
            return (StackListResult.NoSellEntry, unitPrice);
        }

        if (!await this.WaitForAddon("RetainerSell", cancellationToken))
        {
            return (StackListResult.SellWindowFailed, unitPrice);
        }

        if (unitPrice == null)
        {
            if (refreshMarketPrice)
            {
                this.StatusMessage = "正在查询市场时价……";
                unitPrice = await this.QueryRecommendedPrice(worldId, itemId, isHq, cancellationToken);
            }

            unitPrice ??= this.undercutService.GetRecommendedUnitPrice(worldId, itemId, isHq, 1, false)?.Amount;
            if (unitPrice == null)
            {
                await this.CloseAddon("RetainerSell", cancellationToken);
                return (StackListResult.NoPrice, null);
            }
        }

        // Setting the price only updates the numeric input; abort if it
        // fails so the stack is never confirmed at a stale or zero price.
        if (!await this.SetRetainerSellPrice(unitPrice.Value))
        {
            await this.CloseAddon("RetainerSell", cancellationToken);
            return (StackListResult.PriceFailed, unitPrice);
        }

        // The quantity defaults to the full stack when listing from the
        // inventory; only a smaller group needs the input changed.
        var listQuantity = quantity > 0 && quantity < inventorySlot.Value.Quantity ? quantity : inventorySlot.Value.Quantity;
        if (listQuantity < inventorySlot.Value.Quantity && !await this.SetRetainerSellQuantity(listQuantity))
        {
            await this.CloseAddon("RetainerSell", cancellationToken);
            return (StackListResult.QuantityFailed, unitPrice);
        }

        var marketBefore = await this.GetMarketSlotItems();

        // Callback 0 is the confirm button.
        if (!await this.ClickRetainerSellCallback(0))
        {
            await this.CloseAddon("RetainerSell", cancellationToken);
            return (StackListResult.ConfirmFailed, unitPrice);
        }

        await this.WaitUntilAddonGone("RetainerSell", cancellationToken);

        // Check the new listing's quantity, so a quantity input the game
        // ignored cannot silently list whole stacks over and over.
        for (var wait = 0; wait < 30; wait++)
        {
            var marketAfter = await this.GetMarketSlotItems();
            var newListing = marketAfter.FirstOrDefault(
                pair => pair.Value.ItemId == itemId && (!marketBefore.TryGetValue(pair.Key, out var before) || before.ItemId == 0));
            if (newListing.Value.ItemId == itemId)
            {
                if (newListing.Value.Quantity != listQuantity)
                {
                    this.pluginLog.Warning(
                        $"Batch listing: item {itemId} was listed with quantity {newListing.Value.Quantity}, expected {listQuantity}.");
                    return (StackListResult.QuantityMismatch, unitPrice);
                }

                break;
            }

            await Task.Delay(100, cancellationToken);
        }

        return (StackListResult.Listed, unitPrice);
    }

    private static string DescribeStopReason(StackListResult result, int quantity)
    {
        return result switch
        {
            StackListResult.MarketClosed => "出售品列表已关闭",
            StackListResult.NoFreeSlot => "出售槽位已满",
            StackListResult.NoInventoryStack => quantity > 0 ? $"背包和雇员背包中已无数量不少于 {quantity} 的该物品堆叠" : "背包和雇员背包中已无该物品",
            StackListResult.ContextMenuFailed => "无法打开物品右键菜单",
            StackListResult.NoSellEntry => "右键菜单中没有“出售”选项",
            StackListResult.SellWindowFailed => "出售窗口未打开",
            StackListResult.NoPrice => "无法获取推荐价格；请先在市场查询一次该物品的时价",
            StackListResult.PriceFailed => "设置价格失败",
            StackListResult.QuantityFailed => "设置单组数量失败",
            StackListResult.QuantityMismatch => "上架数量与单组数量不符，已停止以免继续整堆上架",
            StackListResult.ConfirmFailed => "确认上架失败",
            StackListResult.InventoryFull => "背包已满，无法从雇员背包取出该物品",
            StackListResult.WithdrawFailed => "从雇员背包取出物品未生效",
            _ => "上架中止",
        };
    }

    private int ClampQuantity(uint itemId, int quantity)
    {
        var stackSize = this.itemSheet.GetRowOrDefault(itemId)?.StackSize ?? 1;
        return Math.Clamp(quantity, 1, (int)Math.Max(1u, stackSize));
    }

    /// <summary>
    /// Counts the market listings per item, quality and quantity.
    /// </summary>
    private Task<Dictionary<(uint ItemId, bool IsHq, int Quantity), int>> GetMarketListingCounts()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var counts = new Dictionary<(uint ItemId, bool IsHq, int Quantity), int>();
            unsafe
            {
                var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                if (container == null || !container->IsLoaded)
                {
                    return counts;
                }

                for (var index = 0; index < container->Size; index++)
                {
                    var item = &container->Items[index];
                    if (item->ItemId == 0)
                    {
                        continue;
                    }

                    var key = (item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), (int)item->Quantity);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }

            return counts;
        });
    }

    private Task<Dictionary<int, (uint ItemId, int Quantity)>> GetMarketSlotItems()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var items = new Dictionary<int, (uint ItemId, int Quantity)>();
            unsafe
            {
                var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                if (container == null || !container->IsLoaded)
                {
                    return items;
                }

                for (var index = 0; index < container->Size; index++)
                {
                    var item = &container->Items[index];
                    items[index] = (item->ItemId, item->ItemId == 0 ? 0 : (int)item->Quantity);
                }
            }

            return items;
        });
    }

    private async Task RunRetractAsync(bool returnToRetainer, int count, CancellationToken cancellationToken)
    {
        var retracted = 0;
        var target = returnToRetainer ? "雇员" : "自己";
        try
        {
            while (retracted < count)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!await this.WaitForAddon("RetainerSellList", cancellationToken, 10))
                {
                    this.StatusMessage = $"出售品列表已关闭，批量收回中止（已收回 {retracted}/{count} 件）。";
                    return;
                }

                var remaining = await this.CountMarketItems();
                if (remaining == 0)
                {
                    this.StatusMessage = $"批量收回结束：已收回 {retracted}/{count} 件，出售列表已空。";
                    return;
                }

                // Rows shift up after each removal, so always operate on row 0.
                if (!await this.SelectListedItem(0) ||
                    !await this.WaitForAddon("ContextMenu", cancellationToken, 20))
                {
                    this.StatusMessage = $"无法打开在售物品右键菜单（已收回 {retracted}/{count} 件）。";
                    return;
                }

                var entrySelected = returnToRetainer
                    ? await this.SelectContextMenuEntry(["收回给雇员"], ["Return to Retainer"])
                    : await this.SelectContextMenuEntry(["收回给自己"], ["Return to Inventory", "Take Back"]);
                if (!entrySelected)
                {
                    this.StatusMessage = $"右键菜单中没有“收回给{target}”选项（已收回 {retracted}/{count} 件）。";
                    return;
                }

                // Wait until the listing actually disappears; if it does not
                // (for example the inventory is full), abort instead of firing
                // the same callback forever.
                var removed = false;
                for (var wait = 0; wait < 30; wait++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(100, cancellationToken);
                    if (await this.CountMarketItems() < remaining)
                    {
                        removed = true;
                        break;
                    }
                }

                if (!removed)
                {
                    this.StatusMessage = $"收回未生效，批量收回中止（已收回 {retracted}/{count} 件）；请检查背包或雇员的剩余空间。";
                    return;
                }

                retracted++;
                this.StatusMessage = $"已收回给{target} {retracted}/{count} 件……";
                this.pluginLog.Information($"Batch retract: removed listing {retracted}/{count}, returnToRetainer={returnToRetainer}.");
                await Task.Delay(300, cancellationToken);
            }

            this.StatusMessage = $"批量收回给{target}完成：{retracted}/{count} 件。";
        }
        catch (OperationCanceledException)
        {
            this.StatusMessage = $"批量收回已取消（已收回 {retracted}/{count} 件）。";
            this.pluginLog.Information("Batch retract cancelled.");
        }
        catch (Exception ex)
        {
            this.StatusMessage = $"批量收回失败（已收回 {retracted}/{count} 件），请查看日志。";
            this.pluginLog.Error($"Batch retract failed: {ex}");
        }
        finally
        {
            this.IsRunning = false;
        }
    }

    private async Task RunRetractItemAsync(
        uint itemId,
        bool isHq,
        bool returnToRetainer,
        int count,
        CancellationToken cancellationToken)
    {
        var retracted = 0;
        var target = returnToRetainer ? "雇员" : "自己";
        try
        {
            while (retracted < count)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!await this.WaitForAddon("RetainerSellList", cancellationToken, 10))
                {
                    this.StatusMessage = $"出售品列表已关闭，撤回中止（已撤回 {retracted}/{count} 组）。";
                    return;
                }

                var row = await this.FindListedRow(itemId, isHq, cancellationToken);
                if (row == null)
                {
                    this.StatusMessage = $"撤回结束：已撤回 {retracted}/{count} 组，出售列表中已无该商品。";
                    return;
                }

                var remaining = await this.CountMarketItems();
                if (!await this.SelectListedItem(row.Value) ||
                    !await this.WaitForAddon("ContextMenu", cancellationToken, 20))
                {
                    this.StatusMessage = $"无法打开在售物品右键菜单（已撤回 {retracted}/{count} 组）。";
                    return;
                }

                var entrySelected = returnToRetainer
                    ? await this.SelectContextMenuEntry(["收回给雇员"], ["Return to Retainer"])
                    : await this.SelectContextMenuEntry(["收回给自己"], ["Return to Inventory", "Take Back"]);
                if (!entrySelected)
                {
                    this.StatusMessage = $"右键菜单中没有“收回给{target}”选项（已撤回 {retracted}/{count} 组）。";
                    return;
                }

                var removed = false;
                for (var wait = 0; wait < 30; wait++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(100, cancellationToken);
                    if (await this.CountMarketItems() < remaining)
                    {
                        removed = true;
                        break;
                    }
                }

                if (!removed)
                {
                    this.StatusMessage = $"撤回未生效，撤回中止（已撤回 {retracted}/{count} 组）；请检查背包或雇员的剩余空间。";
                    return;
                }

                retracted++;
                this.StatusMessage = $"已撤回给{target} {retracted}/{count} 组……";
                this.pluginLog.Information($"Batch retract item: removed listing {retracted}/{count} of item {itemId}.");
                await Task.Delay(300, cancellationToken);
            }

            this.StatusMessage = $"撤回目标商品给{target}完成：{retracted}/{count} 组。";
        }
        catch (OperationCanceledException)
        {
            this.StatusMessage = $"撤回已取消（已撤回 {retracted}/{count} 组）。";
            this.pluginLog.Information("Batch retract item cancelled.");
        }
        catch (Exception ex)
        {
            this.StatusMessage = $"撤回失败（已撤回 {retracted}/{count} 组），请查看日志。";
            this.pluginLog.Error($"Batch retract item failed: {ex}");
        }
        finally
        {
            this.IsRunning = false;
        }
    }

    /// <summary>
    /// Returns the RetainerSellList row showing a listing of the item, or null
    /// when none is listed. The list rows are not in container slot order, so
    /// the slot is mapped through the addon's own ordering; the lookup retries
    /// until that ordering has caught up with the container after a removal.
    /// </summary>
    private async Task<int?> FindListedRow(uint itemId, bool isHq, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (found, row) = await this.framework.RunOnFrameworkThread<(bool Found, int? Row)>(() =>
            {
                unsafe
                {
                    var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                    if (container == null || !container->IsLoaded)
                    {
                        return (false, null);
                    }

                    var order = this.atkOrderService.GetCurrentOrder();
                    var listed = 0;
                    int? matchingSlot = null;
                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = &container->Items[index];
                        if (item->ItemId == 0)
                        {
                            continue;
                        }

                        listed++;
                        if (matchingSlot == null &&
                            item->ItemId == itemId &&
                            item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == isHq)
                        {
                            matchingSlot = index;
                        }
                    }

                    if (matchingSlot == null)
                    {
                        return (true, null);
                    }

                    if (order == null || order.Count != listed || !order.TryGetValue(matchingSlot.Value, out var menuIndex))
                    {
                        return (false, null);
                    }

                    return (true, menuIndex);
                }
            });

            if (found)
            {
                return row;
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new InvalidOperationException("The retainer sell list order did not match the market container.");
    }

    private Task<int> CountMarketItems()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                if (container == null || !container->IsLoaded)
                {
                    return 0;
                }

                var count = 0;
                for (var index = 0; index < container->Size; index++)
                {
                    if (container->Items[index].ItemId != 0)
                    {
                        count++;
                    }
                }

                return count;
            }
        });
    }

    private Task<bool> SelectListedItem(int rowIndex)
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

    private Task<bool> HasFreeMarketSlot()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                if (container == null || !container->IsLoaded)
                {
                    return false;
                }

                for (var index = 0; index < container->Size; index++)
                {
                    if (container->Items[index].ItemId == 0)
                    {
                        return true;
                    }
                }

                return false;
            }
        });
    }

    /// <summary>
    /// Finds an inventory stack of the item. With a minimum quantity, the smallest stack holding at least that
    /// many units is used so large stacks are kept whole for as long as possible.
    /// </summary>
    private Task<(InventoryType Type, int Slot, int Quantity)?> FindInventoryStack(uint itemId, bool isHq, int minimumQuantity)
    {
        return this.framework.RunOnFrameworkThread<(InventoryType Type, int Slot, int Quantity)?>(() =>
        {
            unsafe
            {
                (InventoryType Type, int Slot, int Quantity)? best = null;
                foreach (var inventoryType in PlayerInventoryTypes)
                {
                    var container = this.inventoryService.GetInventoryContainer(inventoryType);
                    if (container == null || !container->IsLoaded)
                    {
                        continue;
                    }

                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = &container->Items[index];
                        if (item->ItemId != itemId ||
                            item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != isHq)
                        {
                            continue;
                        }

                        var quantity = (int)item->Quantity;
                        if (minimumQuantity <= 0)
                        {
                            return (inventoryType, item->Slot, quantity);
                        }

                        if (quantity >= minimumQuantity && (best == null || quantity < best.Value.Quantity))
                        {
                            best = (inventoryType, item->Slot, quantity);
                        }
                    }
                }

                return best;
            }
        });
    }

    /// <summary>
    /// Works out which retainers to fetch the missing template groups from, using the recorded retainer bags.
    /// Leftovers of a fetched stack (and stacks already in the player's bags) are counted towards later groups of
    /// the same item, and no more stacks are fetched than the player's bags have free slots for.
    /// </summary>
    /// <param name="missing">Per recipient retainer, the groups that had no stock when it was visited.</param>
    /// <param name="retainers">All retainers of the character, in display order.</param>
    public Task<RetainerTransferPlan> PlanTransfersAsync(
        IReadOnlyList<(Character Recipient, List<(uint ItemId, bool IsHq, int Quantity)> Groups)> missing,
        IReadOnlyList<Character> retainers)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var freeSlots = 0;
            var playerStacks = new Dictionary<(uint ItemId, bool IsHq), List<int>>();
            unsafe
            {
                foreach (var inventoryType in PlayerInventoryTypes)
                {
                    var container = this.inventoryService.GetInventoryContainer(inventoryType);
                    if (container == null || !container->IsLoaded)
                    {
                        continue;
                    }

                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = &container->Items[index];
                        if (item->ItemId == 0)
                        {
                            freeSlots++;
                            continue;
                        }

                        var key = (item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality));
                        if (!playerStacks.TryGetValue(key, out var quantities))
                        {
                            playerStacks[key] = quantities = [];
                        }

                        quantities.Add((int)item->Quantity);
                    }
                }
            }

            var donorStacks = new Dictionary<ulong, Dictionary<(uint ItemId, bool IsHq), List<int>>>();
            foreach (var retainer in retainers)
            {
                var snapshot = this.retainerInventoryCacheService.GetSnapshot(retainer.CharacterId);
                if (snapshot == null)
                {
                    continue;
                }

                donorStacks[retainer.CharacterId] = snapshot.Stacks
                    .GroupBy(stack => (stack.ItemId, stack.IsHq))
                    .ToDictionary(group => group.Key, group => group.Select(stack => stack.Quantity).ToList());
            }

            var transfers = new Dictionary<ulong, List<(uint ItemId, bool IsHq, int Quantity)>>();
            var recipients = new HashSet<ulong>();
            var unplanned = 0;
            foreach (var (recipient, groups) in missing)
            {
                foreach (var group in groups)
                {
                    var key = (group.ItemId, group.IsHq);
                    if (TakeSmallestSufficient(playerStacks.GetValueOrDefault(key), group.Quantity) is { } leftover)
                    {
                        AddStack(playerStacks, key, leftover);
                        recipients.Add(recipient.CharacterId);
                        continue;
                    }

                    var planned = false;
                    if (freeSlots > 0)
                    {
                        foreach (var donor in retainers)
                        {
                            if (donor.CharacterId == recipient.CharacterId ||
                                !donorStacks.TryGetValue(donor.CharacterId, out var stacks) ||
                                TakeSmallestSufficient(stacks.GetValueOrDefault(key), group.Quantity) is not { } rest)
                            {
                                continue;
                            }

                            if (!transfers.TryGetValue(donor.CharacterId, out var donorTransfers))
                            {
                                transfers[donor.CharacterId] = donorTransfers = [];
                            }

                            donorTransfers.Add(group);
                            freeSlots--;
                            AddStack(playerStacks, key, rest);
                            recipients.Add(recipient.CharacterId);
                            planned = true;
                            break;
                        }
                    }

                    if (!planned)
                    {
                        unplanned++;
                    }
                }
            }

            var plan = new RetainerTransferPlan(
                retainers.Where(retainer => transfers.ContainsKey(retainer.CharacterId))
                         .Select(retainer => new RetainerTransfer(retainer, transfers[retainer.CharacterId]))
                         .ToList(),
                recipients,
                unplanned);
            this.pluginLog.Information(
                $"Retainer transfer plan: {plan.Transfers.Sum(transfer => transfer.Stacks.Count)} stack(s) from {plan.Transfers.Count} retainer(s) " +
                $"for {recipients.Count} retainer(s); {unplanned} group(s) have no known stock; {freeSlots} free bag slot(s) left.");
            return plan;
        });

        // Removes the smallest quantity of at least the requested amount and returns what remains of it.
        static int? TakeSmallestSufficient(List<int>? quantities, int quantity)
        {
            if (quantities == null)
            {
                return null;
            }

            var best = -1;
            for (var index = 0; index < quantities.Count; index++)
            {
                if (quantities[index] >= quantity && (best < 0 || quantities[index] < quantities[best]))
                {
                    best = index;
                }
            }

            if (best < 0)
            {
                return null;
            }

            var rest = quantities[best] - quantity;
            quantities.RemoveAt(best);
            return rest;
        }

        static void AddStack(Dictionary<(uint ItemId, bool IsHq), List<int>> stacks, (uint ItemId, bool IsHq) key, int quantity)
        {
            if (quantity <= 0)
            {
                return;
            }

            if (!stacks.TryGetValue(key, out var quantities))
            {
                stacks[key] = quantities = [];
            }

            quantities.Add(quantity);
        }
    }

    /// <summary>
    /// Takes the planned stacks out of the summoned donor retainer's bag into the player's bags, so the recipient
    /// retainers can list them afterwards.
    /// </summary>
    /// <returns>The number of stacks moved.</returns>
    public async Task<int> WithdrawForTransferAsync(RetainerTransfer transfer, CancellationToken cancellationToken)
    {
        var donor = transfer.Donor;
        var loaded = false;
        for (var wait = 0; wait < 50 && !loaded; wait++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            loaded = await this.framework.RunOnFrameworkThread(() => this.retainerInventoryCacheService.IsBagLoaded(donor.CharacterId));
            if (!loaded)
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        if (!loaded)
        {
            this.pluginLog.Warning($"Retainer transfer: the bag of {donor.Name} did not load; skipping it.");
            return 0;
        }

        // Let the remaining container packets settle before reading slots.
        await Task.Delay(300, cancellationToken);
        await this.framework.RunOnFrameworkThread(this.retainerInventoryCacheService.CaptureActiveRetainer);

        var moved = 0;
        foreach (var stack in transfer.Stacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.StatusMessage = $"正在从雇员 {donor.Name} 取出物品（{moved + 1}/{transfer.Stacks.Count}）……";
            var result = await this.WithdrawFromActiveRetainerAsync(stack.ItemId, stack.IsHq, stack.Quantity, cancellationToken);
            if (result == WithdrawResult.Moved)
            {
                moved++;
                await Task.Delay(300, cancellationToken);
                continue;
            }

            if (result == WithdrawResult.NotFound)
            {
                // The recorded bag was stale.
                this.pluginLog.Information(
                    $"Retainer transfer: {donor.Name} no longer has item {stack.ItemId} ({(stack.IsHq ? "HQ" : "NQ")}) x{stack.Quantity}.");
                continue;
            }

            this.pluginLog.Warning(
                result == WithdrawResult.InventoryFull
                    ? $"Retainer transfer: the player's bags are full; stopping withdrawals from {donor.Name}."
                    : $"Retainer transfer: taking item {stack.ItemId} out of {donor.Name}'s bag did not take effect; stopping withdrawals from {donor.Name}.");
            break;
        }

        await this.framework.RunOnFrameworkThread(this.retainerInventoryCacheService.CaptureActiveRetainer);
        this.StatusMessage = $"已从雇员 {donor.Name} 取出 {moved}/{transfer.Stacks.Count} 组物品。";
        this.pluginLog.Information($"Retainer transfer: moved {moved}/{transfer.Stacks.Count} stack(s) out of {donor.Name}'s bag.");
        return moved;
    }

    /// <summary>
    /// Moves one stack of the item from the summoned retainer's bag into a free slot of the player's bags. With a
    /// minimum quantity, the smallest stack holding at least that many units is taken.
    /// </summary>
    private async Task<WithdrawResult> WithdrawFromActiveRetainerAsync(
        uint itemId,
        bool isHq,
        int minimumQuantity,
        CancellationToken cancellationToken)
    {
        var move = await this.framework.RunOnFrameworkThread<(WithdrawResult Result, InventoryType Type, int Slot)>(() =>
        {
            unsafe
            {
                var retainerId = this.characterMonitorService.ActiveRetainerId;
                if (!this.retainerInventoryCacheService.IsBagLoaded(retainerId))
                {
                    this.pluginLog.Verbose("Retainer withdrawal: the summoned retainer's bag is not loaded.");
                    return (WithdrawResult.NotFound, default, 0);
                }

                (InventoryType Type, int Slot, int Quantity)? source = null;
                foreach (var inventoryType in RetainerInventoryCacheService.RetainerPageTypes)
                {
                    var container = this.inventoryService.GetInventoryContainer(inventoryType);
                    for (var index = 0; index < container->Size; index++)
                    {
                        var item = &container->Items[index];
                        if (item->ItemId != itemId ||
                            item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != isHq)
                        {
                            continue;
                        }

                        var quantity = (int)item->Quantity;
                        if (minimumQuantity <= 0)
                        {
                            source ??= (inventoryType, index, quantity);
                            continue;
                        }

                        if (quantity >= minimumQuantity && (source == null || quantity < source.Value.Quantity))
                        {
                            source = (inventoryType, index, quantity);
                        }
                    }
                }

                if (source == null)
                {
                    return (WithdrawResult.NotFound, default, 0);
                }

                (InventoryType Type, int Slot)? destination = null;
                foreach (var inventoryType in PlayerInventoryTypes)
                {
                    var container = this.inventoryService.GetInventoryContainer(inventoryType);
                    if (container == null || !container->IsLoaded)
                    {
                        continue;
                    }

                    for (var index = 0; index < container->Size && destination == null; index++)
                    {
                        if (container->Items[index].ItemId == 0)
                        {
                            destination = (inventoryType, index);
                        }
                    }

                    if (destination != null)
                    {
                        break;
                    }
                }

                if (destination == null)
                {
                    return (WithdrawResult.InventoryFull, default, 0);
                }

                var manager = InventoryManager.Instance();
                if (manager == null)
                {
                    return (WithdrawResult.Failed, default, 0);
                }

                // An empty destination slot means the whole stack moves and nothing is merged or swapped.
                manager->MoveItemSlot(
                    source.Value.Type,
                    (ushort)source.Value.Slot,
                    destination.Value.Type,
                    (ushort)destination.Value.Slot,
                    true);
                this.pluginLog.Information(
                    $"Retainer withdrawal: moving item {itemId} ({(isHq ? "HQ" : "NQ")}) x{source.Value.Quantity} from {source.Value.Type}[{source.Value.Slot}] to {destination.Value.Type}[{destination.Value.Slot}].");
                return (WithdrawResult.Moved, destination.Value.Type, destination.Value.Slot);
            }
        });

        if (move.Result != WithdrawResult.Moved)
        {
            return move.Result;
        }

        for (var wait = 0; wait < 30; wait++)
        {
            await Task.Delay(100, cancellationToken);
            var arrived = await this.framework.RunOnFrameworkThread(() =>
            {
                unsafe
                {
                    var container = this.inventoryService.GetInventoryContainer(move.Type);
                    if (container == null || !container->IsLoaded || move.Slot >= container->Size)
                    {
                        return false;
                    }

                    var item = &container->Items[move.Slot];
                    return item->ItemId == itemId && item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == isHq;
                }
            });
            if (arrived)
            {
                await this.framework.RunOnFrameworkThread(this.retainerInventoryCacheService.CaptureActiveRetainer);
                return WithdrawResult.Moved;
            }
        }

        this.pluginLog.Warning($"Retainer withdrawal: item {itemId} did not arrive in {move.Type}[{move.Slot}] within 3 seconds.");
        return WithdrawResult.Failed;
    }

    private Task<int> CountFreeMarketSlots()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var container = this.inventoryService.GetInventoryContainer(InventoryType.RetainerMarket);
                if (container == null || !container->IsLoaded)
                {
                    return 0;
                }

                var free = 0;
                for (var index = 0; index < container->Size; index++)
                {
                    if (container->Items[index].ItemId == 0)
                    {
                        free++;
                    }
                }

                return free;
            }
        });
    }

    private Task<bool> OpenInventoryContextMenu(InventoryType inventoryType, int slot)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var agent = AgentInventoryContext.Instance();
                if (agent == null)
                {
                    return false;
                }

                var ownerAddonId = 0u;
                foreach (var addonName in InventoryAddonNames)
                {
                    var pointer = this.gameGui.GetAddonByName(addonName);
                    if (pointer == IntPtr.Zero)
                    {
                        continue;
                    }

                    var addon = (AtkUnitBase*)pointer.Address;
                    if (addon->IsReady && addon->IsVisible)
                    {
                        ownerAddonId = addon->Id;
                        break;
                    }
                }

                agent->OpenForItemSlot(inventoryType, slot, 0, ownerAddonId);
                return true;
            }
        });
    }

    private Task<bool> SelectPutUpForSale()
    {
        return this.SelectContextMenuEntry(["到市场出售", "出售"], ["Put Up for Sale"]);
    }

    /// <summary>
    /// Selects a ContextMenu entry, trying exact label matches first and then
    /// case-insensitive substring matches, so short CN labels cannot
    /// accidentally match longer unrelated entries.
    /// </summary>
    private Task<bool> SelectContextMenuEntry(string[] exactLabels, string[] fuzzyLabels)
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var pointer = this.gameGui.GetAddonByName("ContextMenu");
                if (pointer == IntPtr.Zero)
                {
                    return false;
                }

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

                var labels = new List<string>();
                for (var index = 0; index < list->ListLength; index++)
                {
                    try
                    {
                        labels.Add(list->GetItemLabel(index).ToString().Trim());
                    }
                    catch
                    {
                        // Context menu text can be invalid while the menu is
                        // being rebuilt; skip that entry safely.
                        labels.Add(string.Empty);
                    }
                }

                var selectedIndex = labels.FindIndex(
                    label => exactLabels.Any(exact => label.Equals(exact, StringComparison.Ordinal)));
                if (selectedIndex < 0)
                {
                    selectedIndex = labels.FindIndex(
                        label => label.Length > 0 &&
                                 fuzzyLabels.Any(fuzzy => label.Contains(fuzzy, StringComparison.OrdinalIgnoreCase)));
                }

                if (selectedIndex < 0)
                {
                    this.pluginLog.Warning(
                        $"Batch listing: no entry matching [{string.Join(", ", exactLabels)}] in context menu; entries: {string.Join(" | ", labels)}.");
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

    private async Task<uint?> QueryRecommendedPrice(uint worldId, uint itemId, bool isHq, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref this.marketBoardRetryRequested, 0);
            Interlocked.Exchange(ref this.lastProcessedMarketItemId, -1);

            // ComparePrices is the game's "view current market price" action.
            await this.ClickRetainerSellCallback(4);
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

                offeringsProcessed = Interlocked.Read(ref this.lastProcessedMarketItemId) == itemId;
                if (offeringsProcessed)
                {
                    result = this.undercutService.GetRecommendedUnitPrice(worldId, itemId, isHq, 1, false)?.Amount;
                    break;
                }

                // The compare-prices callback can be dropped while RetainerSell
                // is still refreshing; issue it once more if the results window
                // never opened.
                if (!comparePricesRetried && wait == 20 && !await this.IsAddonReady("ItemSearchResult"))
                {
                    comparePricesRetried = true;
                    this.pluginLog.Warning(
                        $"Batch listing: the compare-prices window did not open for item {itemId}; clicking compare prices again.");
                    await this.ClickRetainerSellCallback(4);
                }

                await Task.Delay(100, cancellationToken);
            }

            if (Volatile.Read(ref this.marketBoardRetryRequested) != 0 && attempt < 2)
            {
                this.pluginLog.Warning(
                    "Batch listing: market board asked to retry later; closing result window and retrying in 2 seconds.");
                await this.CloseAddon("ItemSearchResult", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }

            if (!offeringsProcessed)
            {
                this.pluginLog.Warning(
                    $"Batch listing: no market board data arrived for item {itemId} within 10 seconds; falling back to the cached price.");
            }

            await this.CloseAddon("ItemSearchResult", cancellationToken);
            return result ?? this.undercutService.GetRecommendedUnitPrice(worldId, itemId, isHq, 1, false)?.Amount;
        }

        return null;
    }

    private void OnMarketOfferingsProcessed(uint worldId, uint itemId)
    {
        if (this.IsListingActive)
        {
            Interlocked.Exchange(ref this.lastProcessedMarketItemId, itemId);
        }
    }

    private void MarketBoardItemRequestReceived(MarketBoardItemRequest request)
    {
        if (this.IsListingActive && request.Status == MarketPriceUpdaterService.RateLimitedStatus)
        {
            Interlocked.Exchange(ref this.marketBoardRetryRequested, 1);
        }
    }

    private Task<bool> ClickRetainerSellCallback(int callbackIndex)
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

    private Task<bool> SetRetainerSellPrice(uint price)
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

    private Task<bool> SetRetainerSellQuantity(int quantity)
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
                if (!this.IsReady(&addon->AtkUnitBase) || addon->Quantity == null)
                {
                    return false;
                }

                addon->Quantity->SetValue(quantity);
                return true;
            }
        });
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

    private async Task<bool> WaitForAddon(string addonName, CancellationToken cancellationToken, int attempts = 30)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await this.IsAddonReady(addonName))
            {
                return true;
            }

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    private async Task WaitUntilAddonGone(string addonName, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await this.IsAddonReady(addonName))
            {
                return;
            }

            await Task.Delay(100, cancellationToken);
        }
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

    private unsafe bool IsReady(AtkUnitBase* addon)
    {
        return addon != null && addon->IsReady && addon->IsVisible;
    }
}

/// <summary>
/// The outcome of topping a retainer's market up to its sale template.
/// </summary>
/// <param name="Listed">Groups listed.</param>
/// <param name="Missing">Groups without stock in the player's or the retainer's own bag, at most as many as free market slots.</param>
public sealed record TemplateListingResult(int Listed, IReadOnlyList<(uint ItemId, bool IsHq, int Quantity)> Missing)
{
    public static TemplateListingResult Empty { get; } = new(0, []);
}

/// <summary>
/// Stacks to take out of one retainer's bag for other retainers' templates.
/// </summary>
public sealed record RetainerTransfer(Character Donor, List<(uint ItemId, bool IsHq, int Quantity)> Stacks);

/// <summary>
/// Which retainers to fetch stacks from, and which retainers to revisit to list them.
/// </summary>
public sealed record RetainerTransferPlan(List<RetainerTransfer> Transfers, HashSet<ulong> Recipients, int UnplannedGroups);
