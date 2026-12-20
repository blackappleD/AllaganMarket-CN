using System.Collections.Generic;

namespace AllaganMarket.Models;

/// <summary>
/// A per-retainer sale template: the stacks the automation keeps listed on that retainer.
/// </summary>
public sealed class RetainerSaleTemplate
{
    public ulong RetainerId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the automation flow lists this template after repricing.
    /// </summary>
    public bool AutoListing { get; set; }

    /// <summary>
    /// Gets or sets the template rows; every row is one market listing (one group).
    /// </summary>
    public List<RetainerSaleTemplateItem> Items { get; set; } = [];
}

public sealed class RetainerSaleTemplateItem
{
    public uint ItemId { get; set; }

    public bool IsHq { get; set; }

    /// <summary>
    /// Gets or sets the quantity of a single group (listing).
    /// </summary>
    public int Quantity { get; set; } = 1;

    public RetainerSaleTemplateItem Clone()
    {
        return new RetainerSaleTemplateItem
        {
            ItemId = this.ItemId,
            IsHq = this.IsHq,
            Quantity = this.Quantity,
        };
    }
}
