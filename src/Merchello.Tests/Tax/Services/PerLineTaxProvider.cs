using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Tests.Tax.Services;

/// <summary>
/// Works out tax the way real vendors do and keeps every request. One kind reads the tax basis of each line. The other
/// knows only <see cref="TaxCalculationRequest.PricesIncludeTax"/>, like a provider written before lines had one.
/// </summary>
internal sealed class PerLineTaxProvider(bool supportsMixedTaxInclusion, IReadOnlyDictionary<string, decimal> ratesBySku) : TaxProviderBase
{
    public List<TaxCalculationRequest> Requests { get; } = [];

    public TaxCalculationResult? LastResult { get; private set; }

    public override TaxProviderMetadata Metadata => new(
        Alias: "per-line",
        DisplayName: "Per line",
        Icon: null,
        Description: null,
        SupportsRealTimeCalculation: true,
        RequiresApiCredentials: false)
    {
        SupportsMixedTaxInclusion = supportsMixedTaxInclusion
    };

    public override Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        var lines = request.LineItems.Select(item =>
        {
            var rate = item.IsTaxable && !request.IsTaxExempt ? ratesBySku[item.Sku!] / 100m : 0m;
            var amount = item.Amount * item.Quantity;
            var includesTax = supportsMixedTaxInclusion ? item.PricesIncludeTax ?? request.PricesIncludeTax : request.PricesIncludeTax;
            return new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku!,
                IsTaxable = item.IsTaxable,
                TaxRate = rate * 100m,
                TaxAmount = Math.Round(includesTax ? amount - (amount / (1m + rate)) : amount * rate, 2, MidpointRounding.AwayFromZero)
            };
        }).ToList();
        LastResult = TaxCalculationResult.Successful(lines.Sum(l => l.TaxAmount), lines, shippingTax: 0m);
        return Task.FromResult(LastResult);
    }

    public override Task<ShippingTaxConfigurationResult> GetShippingTaxConfigurationAsync(string countryCode, string? stateCode, CancellationToken cancellationToken = default) =>
        Task.FromResult(ShippingTaxConfigurationResult.NotTaxed());
}
