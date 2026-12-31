namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// What a discount that is already on the invoice becomes when the previewed edit is saved.
/// </summary>
public class DiscountPreviewDto
{
    /// <summary>
    /// The ID of the discount line.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The discount amount after the edit, always positive, in the invoice currency.
    /// </summary>
    public decimal Amount { get; set; }

    /// <summary>
    /// The discount value after the edit: a percentage, or an amount in the invoice currency.
    /// </summary>
    public decimal Value { get; set; }

    /// <summary>
    /// <see cref="Amount"/> in the terms of the shown line prices.
    /// </summary>
    public decimal ShownAmount { get; set; }

    /// <summary>
    /// <see cref="Value"/> in the terms of the shown line prices. A percentage stays the same.
    /// </summary>
    public decimal ShownValue { get; set; }

    /// <summary>
    /// Whether saving the edit takes this discount off the invoice.
    /// </summary>
    public bool IsRemoved { get; set; }
}
