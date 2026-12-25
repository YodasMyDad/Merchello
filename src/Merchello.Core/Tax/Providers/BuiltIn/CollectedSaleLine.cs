namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// A line of a <see cref="CollectedSale"/>.
/// </summary>
/// <param name="NetAmount">What was paid for the whole line, without tax.</param>
/// <param name="Tax">The tax that was paid for the whole line.</param>
internal sealed record CollectedSaleLine(
    Guid? LineItemId,
    string Sku,
    string Name,
    int Quantity,
    decimal NetAmount,
    decimal Tax,
    Guid? TaxGroupId,
    string? TaxCode,
    bool IsTaxable);
