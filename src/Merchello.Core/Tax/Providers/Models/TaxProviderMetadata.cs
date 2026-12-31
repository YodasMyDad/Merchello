namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Metadata describing a tax provider's capabilities and display information.
/// </summary>
public record TaxProviderMetadata(
    string Alias,
    string DisplayName,
    string? Icon,
    string? Description,
    bool SupportsRealTimeCalculation,
    bool RequiresApiCredentials,
    string? SetupInstructions = null,
    string? IconSvg = null)
{
    /// <summary>
    /// True when one calculation can hold lines priced with tax and lines priced without it, marked by
    /// <see cref="TaxableLineItem.PricesIncludeTax"/>. When false, such an order is sent with every line priced without tax.
    /// </summary>
    public bool SupportsMixedTaxInclusion { get; init; }
}
