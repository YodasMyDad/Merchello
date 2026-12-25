using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.Tax.Providers;

namespace Merchello.Tests.DraftOrders;

/// <summary>An external tax provider that remembers what it was asked and what it answered.</summary>
internal sealed class RecordingTaxProvider : DeterministicExternalTaxProvider
{
    public List<(TaxCalculationRequest Request, TaxCalculationResult Result)> Calls { get; } = [];

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken cancellationToken = default)
    {
        var result = await base.CalculateOrderTaxAsync(request, cancellationToken);
        Calls.Add((request, result));
        return result;
    }

    public ValueTask SetAsync(decimal lineRate, decimal shippingRate, bool isDown = false) =>
        ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["lineRate"] = lineRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["shippingRate"] = shippingRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["shouldFail"] = isDown ? "true" : "false"
        }));
}
