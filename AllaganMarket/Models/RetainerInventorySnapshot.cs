using System;
using System.Collections.Generic;

namespace AllaganMarket.Models;

/// <summary>
/// The last seen contents of a retainer's bag (RetainerPage1-7). Retainer bags are only readable while that
/// retainer is summoned, so this is what the automation uses to decide which retainer to fetch items from.
/// It can be stale; the live bag is always re-read before anything is moved.
/// </summary>
public sealed class RetainerInventorySnapshot
{
    public DateTime UpdatedAt { get; set; }

    public List<RetainerInventoryStack> Stacks { get; set; } = [];
}

public sealed class RetainerInventoryStack
{
    public uint ItemId { get; set; }

    public bool IsHq { get; set; }

    public int Quantity { get; set; }
}
