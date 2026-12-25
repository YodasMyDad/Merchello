using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What an edit did to the discounts that were already on the invoice.
/// </summary>
internal sealed class EditedDiscountResult
{
    /// <summary>Discount lines that no longer apply.</summary>
    public List<LineItem> Removed { get; } = [];

    /// <summary>Discount lines for items that a promotion now covers.</summary>
    public List<LineItem> Added { get; } = [];

    /// <summary>What to tell staff.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>What to write in the order's history.</summary>
    public List<string> Changes { get; } = [];

    /// <summary>The new worth, in the store currency, of each promotion that changed.</summary>
    public Dictionary<Guid, decimal> UsageAmounts { get; } = [];
}
