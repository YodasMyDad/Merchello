using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Services.Models;

public class TaxOrchestrationRequest
{
    public required Address ShippingAddress { get; init; }

    public Address? BillingAddress { get; init; }

    /// <summary>
    /// Optional warehouse/store origin address used when <see cref="TaxCalculationSource"/> is Origin.
    /// </summary>
    public Address? OriginAddress { get; init; }

    /// <summary>
    /// Whether tax is calculated using Destination (default) or Origin address.
    /// </summary>
    public TaxCalculationSource TaxCalculationSource { get; init; } = TaxCalculationSource.Destination;

    public required string CurrencyCode { get; init; }

    public required List<TaxableLineItem> LineItems { get; init; }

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
}
