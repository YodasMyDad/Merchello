using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// A promotion on an invoice that is being edited.
/// </summary>
internal sealed class EditedPromotion(Guid id, List<LineItem> before, List<LineItem> after)
{
    /// <summary>The discount's ID, or the line's ID when an old order did not record it.</summary>
    public Guid Id { get; } = id;

    /// <summary>Its discount lines before the edit.</summary>
    public List<LineItem> Before { get; } = before;

    /// <summary>The ones still on the invoice.</summary>
    public List<LineItem> After { get; } = after;

    /// <summary>Lines added because more items now earn it.</summary>
    public List<LineItem> Added { get; } = [];

    /// <summary>The name staff know it by.</summary>
    public string Name { get; } = before[0].Name ?? "Discount";

    /// <summary>The discount as it is now, or null when it was deleted.</summary>
    public Discount? Rule { get; set; }

    /// <summary>True when the rule still gives the amount on the invoice, so it can be used for the edited lines.</summary>
    public bool IsMatched { get; set; }

    /// <summary>What the rule gives for the lines before the edit.</summary>
    public EarnedDiscount EarnedBefore { get; set; } = EarnedDiscount.None;

    /// <summary>True when the edit takes the order below the promotion's minimum.</summary>
    public bool MissesMinimum { get; set; }

    /// <summary>
    /// True when staff removed the promotion, rather than the items it was given for.
    /// </summary>
    public bool WasTakenOffByStaff(IReadOnlyList<EditedDiscountLine> linesAfter, Func<LineItem, LineItem, bool> isLinked) =>
        After.Count == 0 &&
        Before.Any(d =>
            (string.IsNullOrEmpty(d.DependantLineItemSku) && !d.GetParentLineItemId().HasValue) ||
            linesAfter.Any(l => isLinked(d, l.Line)));
}
