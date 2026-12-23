using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Services.Models;

public class TaxOrchestrationRequest
{
    public required Address ShippingAddress { get; init; }

    public Address? BillingAddress { get; init; }

    /// <summary>
    /// Optional warehouse/store ship-from origin address forwarded to external tax providers
    /// and used as the tax evaluation address when <see cref="TaxCalculationSource"/> is Origin.
    /// </summary>
    public Address? OriginAddress { get; init; }

    /// <summary>
    /// Whether tax is calculated using Destination (default) or Origin address.
    /// </summary>
    public TaxCalculationSource TaxCalculationSource { get; init; } = TaxCalculationSource.Destination;

    public required string CurrencyCode { get; init; }

    public required List<TaxableLineItem> LineItems { get; init; }

    /// <summary>
    /// Builds <see cref="LineItems"/> again from the rates a provider returned. Set only when some prices include tax
    /// and others do not: an order discount is then shared out by what lines cost with tax, so it depends on the rates.
    /// </summary>
    internal Func<IReadOnlyCollection<LineTaxResult>, List<TaxableLineItem>>? RebuildLineItems { get; init; }

    public decimal ShippingAmount { get; init; }

    public Guid? CustomerId { get; init; }

    public string? CustomerEmail { get; init; }

    public bool IsTaxExempt { get; init; }

    public string? TaxExemptionNumber { get; init; }

    public DateTime? TransactionDate { get; init; }

    public string? ReferenceNumber { get; init; }

    public bool AllowEstimate { get; init; }

    /// <summary>
    /// When true, catalog line item amounts already include tax (gross pricing, P4.1).
    /// </summary>
    public bool PricesIncludeTax { get; init; }

    /// <summary>
    /// When true, shipping amount already includes tax (P4.1).
    /// </summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>
    /// Optional store home tax rate percentage fallback for tax-exclusive external providers (e.g. TaxJar)
    /// when catalog/shipping prices include embedded home tax.
    /// </summary>
    public decimal? HomeTaxRate { get; init; }

    /// <summary>
    /// Optional per-TaxGroupId home tax rate percentages for stripping embedded home tax before calling
    /// tax-exclusive external providers.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal>? HomeTaxRatesByGroup { get; init; }

    /// <summary>
    /// Optional provider-specific extended data forwarded to external tax providers
    /// (for example <c>taxjar:exemption_type</c>).
    /// </summary>
    public Dictionary<string, string>? ExtendedData { get; init; }
}
