using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AllaganMarket.Models;
using AllaganMarket.Services.Interfaces;

using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Game;

using Microsoft.Extensions.Hosting;

namespace AllaganMarket.Services;

/// <summary>
/// Remembers what each retainer holds in its bag. A retainer's bag is only in memory while that retainer is
/// summoned, so the automation needs this record to know which retainer to fetch a template item from.
/// </summary>
public sealed class RetainerInventoryCacheService : IHostedService
{
    public static readonly InventoryType[] RetainerPageTypes =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private static readonly TimeSpan CaptureInterval = TimeSpan.FromSeconds(1);

    private readonly IFramework framework;
    private readonly IPluginLog pluginLog;
    private readonly ICharacterMonitorService characterMonitorService;
    private readonly IInventoryService inventoryService;
    private readonly Configuration configuration;

    private DateTime nextCapture = DateTime.MinValue;

    public RetainerInventoryCacheService(
        IFramework framework,
        IPluginLog pluginLog,
        ICharacterMonitorService characterMonitorService,
        IInventoryService inventoryService,
        Configuration configuration)
    {
        this.framework = framework;
        this.pluginLog = pluginLog;
        this.characterMonitorService = characterMonitorService;
        this.inventoryService = inventoryService;
        this.configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        this.framework.Update += this.OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        this.framework.Update -= this.OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public RetainerInventorySnapshot? GetSnapshot(ulong retainerId)
    {
        return this.configuration.RetainerInventories.GetValueOrDefault(retainerId);
    }

    /// <summary>
    /// Whether the summoned retainer is <paramref name="retainerId"/> and its whole bag has arrived. Must be called
    /// on the framework thread.
    /// </summary>
    public unsafe bool IsBagLoaded(ulong retainerId)
    {
        if (retainerId == 0 || this.characterMonitorService.ActiveRetainerId != retainerId)
        {
            return false;
        }

        // Every page has to have arrived for this retainer: until then the other pages still hold the bag of the
        // retainer summoned before.
        foreach (var inventoryType in RetainerPageTypes)
        {
            var container = this.inventoryService.GetInventoryContainer(inventoryType);
            if (!this.inventoryService.HasSeenRetainerInventory(retainerId, (uint)inventoryType) ||
                container == null ||
                !container->IsLoaded)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Records the summoned retainer's bag. Must be called on the framework thread.
    /// </summary>
    /// <returns>true when the bag was loaded and recorded.</returns>
    public unsafe bool CaptureActiveRetainer()
    {
        var retainerId = this.characterMonitorService.ActiveRetainerId;
        if (!this.IsBagLoaded(retainerId))
        {
            return false;
        }

        var stacks = new List<RetainerInventoryStack>();
        foreach (var inventoryType in RetainerPageTypes)
        {
            var container = this.inventoryService.GetInventoryContainer(inventoryType);
            for (var index = 0; index < container->Size; index++)
            {
                var item = &container->Items[index];
                if (item->ItemId == 0)
                {
                    continue;
                }

                stacks.Add(
                    new RetainerInventoryStack
                    {
                        ItemId = item->ItemId,
                        IsHq = item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                        Quantity = (int)item->Quantity,
                    });
            }
        }

        stacks = stacks.OrderBy(stack => stack.ItemId).ThenBy(stack => stack.IsHq).ThenBy(stack => stack.Quantity).ToList();
        var existing = this.configuration.RetainerInventories.GetValueOrDefault(retainerId);
        if (existing != null && SameStacks(existing.Stacks, stacks))
        {
            return true;
        }

        this.configuration.RetainerInventories[retainerId] = new RetainerInventorySnapshot
        {
            UpdatedAt = DateTime.UtcNow,
            Stacks = stacks,
        };
        this.configuration.IsDirty = true;
        this.pluginLog.Verbose($"Retainer inventory cache: recorded {stacks.Count} stack(s) for retainer {retainerId}.");
        return true;
    }

    private static bool SameStacks(List<RetainerInventoryStack> left, List<RetainerInventoryStack> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index].ItemId != right[index].ItemId ||
                left[index].IsHq != right[index].IsHq ||
                left[index].Quantity != right[index].Quantity)
            {
                return false;
            }
        }

        return true;
    }

    private void OnFrameworkUpdate(IFramework updatedFramework)
    {
        var now = DateTime.UtcNow;
        if (now < this.nextCapture)
        {
            return;
        }

        this.nextCapture = now + CaptureInterval;
        try
        {
            this.CaptureActiveRetainer();
        }
        catch (Exception ex)
        {
            this.pluginLog.Error(ex, "Retainer inventory cache: failed to record the retainer bag.");
        }
    }
}
