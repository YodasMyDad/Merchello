using Merchello.Core.Checkout.Models;

namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// What the tax provider said about the order that a draft order becomes. It is asked before the draft order is locked,
/// because it may take long, so the draft order must still be the same when the order is made.
/// </summary>
internal sealed class DraftSale
{
    /// <summary>The draft order that the provider was asked about, or null when no order can be made from it.</summary>
    public DraftOrder? Draft { get; private set; }

    public QuoteTerms? Quote { get; private set; }

    public QuoteCalculation? Calculation { get; private set; }

    public string? TaxExemptionNumber { get; private set; }

    /// <summary>What staff must know about the tax, or null.</summary>
    public string? Warning { get; private set; }

    public void Set(DraftOrder draft, QuoteTerms quote, QuoteCalculation calculation, string? taxExemptionNumber, string? warning) =>
        (Draft, Quote, Calculation, TaxExemptionNumber, Warning) = (draft, quote, calculation, taxExemptionNumber, warning);
}
