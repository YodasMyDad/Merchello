using Merchello.Core.Accounting.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Models;

namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// How a draft order has its amounts calculated, and what the store's tax provider answered.
/// </summary>
internal sealed class QuoteCalculation
{
    /// <summary>Staff save the quote now, so its tax is worked out. Otherwise the tax stays as quoted.</summary>
    public bool IsNew { get; init; }

    /// <summary>The tax rates that staff typed themselves, by line. They win over the store and its tax provider.</summary>
    public IReadOnlyDictionary<Guid, decimal> TypedRates { get; init; } = new Dictionary<Guid, decimal>();

    /// <summary>
    /// Set when the quote becomes an order: the tax provider is then told about a sale with this reference. That answer
    /// does not change the amounts.
    /// </summary>
    public string? SaleReference { get; init; }

    public string? TaxExemptionNumber { get; init; }

    /// <summary>
    /// The tax rates of the store's own country that were taken out of the prices, by tax group, or null when none were. See
    /// <see cref="Accounting.Helpers.InvoiceHomeTaxRates"/>.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal>? HomeTaxRates { get; set; }

    /// <summary>The lines after the calculation, with the IDs of the lines of the draft order.</summary>
    public IReadOnlyList<LineItem> Lines { get; set; } = [];

    /// <summary>What the tax provider answered, or null when it was not asked.</summary>
    public TaxOrchestrationResult? ProviderAnswer { get; private set; }

    /// <summary>Whether the tax provider has to be asked. Nobody asks it what an exempt buyer pays.</summary>
    public bool AsksProvider(bool isTaxExempt) => IsNew ? !isTaxExempt : SaleReference != null;

    /// <summary>
    /// Keeps the answer, and gives back what the amounts must be calculated from.
    /// </summary>
    public TaxOrchestrationResult Use(
        TaxOrchestrationResult answer,
        List<TaxableLineItem> lines,
        bool pricesIncludeTax,
        Func<decimal, decimal> round)
    {
        ProviderAnswer = answer;
        if (!IsNew)
        {
            return TaxOrchestrationResult.Centralized();
        }

        return TypedRates.Count == 0 || answer is not { ProviderAlias: { } alias, ProviderResult: { Success: true } result }
            ? answer
            : TaxOrchestrationResult.Provider(alias, UseTypedRates(result, lines, pricesIncludeTax, round));
    }

    private TaxCalculationResult UseTypedRates(
        TaxCalculationResult result,
        List<TaxableLineItem> lines,
        bool pricesIncludeTax,
        Func<decimal, decimal> round)
    {
        var results = result.LineResults.ToList();
        var totalTax = result.TotalTax;
        foreach (var line in lines.Where(line => line.IsTaxable))
        {
            if (line.LineItemId is not { } id || !TypedRates.TryGetValue(id, out var rate))
            {
                continue;
            }

            var amount = line.Amount * line.Quantity;
            var tax = round(line.PricesIncludeTax ?? pricesIncludeTax ? amount - (amount / (1m + (rate / 100m))) : amount * (rate / 100m));
            var index = results.FindIndex(r => r.LineItemId == id);
            index = index >= 0
                ? index
                : results.FindIndex(r => r.LineItemId == null && string.Equals(r.Sku, line.Sku, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                totalTax -= results[index].TaxAmount;
                results.RemoveAt(index);
            }

            totalTax += tax;
            results.Add(new LineTaxResult { LineItemId = id, Sku = line.Sku, TaxRate = rate, TaxAmount = tax });
        }

        return new TaxCalculationResult
        {
            Success = true,
            TotalTax = totalTax,
            ShippingTax = result.ShippingTax,
            LineResults = results,
            TransactionId = result.TransactionId,
            IsEstimated = result.IsEstimated,
            EstimationReason = result.EstimationReason,
            Warnings = result.Warnings
        };
    }
}
