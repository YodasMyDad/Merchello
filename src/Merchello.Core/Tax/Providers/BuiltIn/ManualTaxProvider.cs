using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;

namespace Merchello.Core.Tax.Providers.BuiltIn;

/// <summary>
/// Manual tax provider that uses TaxGroup and TaxGroupRate for location-based tax calculation.
/// Supports shipping tax via regional overrides, fixed shipping tax groups, or proportional mode.
/// </summary>
public class ManualTaxProvider(
    ITaxService taxService,
    ICurrencyService currencyService,
    ITaxCalculationService taxCalculationService) : TaxProviderBase
{
    internal const string Alias = "manual";
    internal const string ShippingTaxGroupKey = "shippingTaxGroupId";

    public override TaxProviderMetadata Metadata => new(
        Alias: Alias,
        DisplayName: "Manual Tax Rates",
        Icon: "icon-calculator",
        Description: "Define tax rates manually per country/state for each tax group",
        SupportsRealTimeCalculation: false,
        RequiresApiCredentials: false,
        SetupInstructions: "Configure tax rates by editing Tax Groups in the Merchello section."
    )
    {
        SupportsMixedTaxInclusion = true
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = "isShippingTaxable",
                Label = "Tax Shipping",
                FieldType = ConfigurationFieldType.Checkbox,
                DefaultValue = "false",
                IsRequired = false,
                Description = "Enable tax on shipping costs. Regional overrides take precedence over this setting."
            },
            new()
            {
                Key = ShippingTaxGroupKey,
                Label = "Shipping Tax Group",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Description = "Tax group for shipping. Leave empty to use proportional rate (weighted average of line items). Regional overrides take precedence."
            }
        ]);
    }

    public override async Task<TaxCalculationResult> CalculateOrderTaxAsync(
        TaxCalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.IsTaxExempt)
        {
            return TaxCalculationResult.ZeroTax(request.LineItems);
        }

        if (string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode))
        {
            return TaxCalculationResult.Failed("Shipping address with country code is required for tax calculation.");
        }

        var lineResults = new List<LineTaxResult>(request.LineItems.Count);
        var countryCode = request.ShippingAddress.CountryCode.Trim().ToUpperInvariant();
        var rawStateCode = request.ShippingAddress.CountyState?.RegionCode;
        var stateCode = string.IsNullOrWhiteSpace(rawStateCode) ? null : rawStateCode.Trim().ToUpperInvariant();
        var rateCache = new Dictionary<Guid, decimal>();

        foreach (var item in request.LineItems)
        {
            decimal taxRate = 0;
            decimal taxAmount = 0;
            var isTaxable = item.IsTaxable && item.TaxGroupId.HasValue;

            if (isTaxable && item.TaxGroupId.HasValue)
            {
                if (!rateCache.TryGetValue(item.TaxGroupId.Value, out taxRate))
                {
                    taxRate = await taxService.GetApplicableRateAsync(
                        item.TaxGroupId.Value,
                        countryCode,
                        stateCode,
                        cancellationToken);
                    rateCache[item.TaxGroupId.Value] = taxRate;
                }

                var lineTotal = currencyService.Round(item.Amount * item.Quantity, request.CurrencyCode);
                if (taxRate > 0m && lineTotal > 0m)
                {
                    if (item.PricesIncludeTax ?? request.PricesIncludeTax)
                    {
                        var netTotal = currencyService.Round(lineTotal / (1m + (taxRate / 100m)), request.CurrencyCode);
                        taxAmount = currencyService.Round(lineTotal - netTotal, request.CurrencyCode);
                    }
                    else
                    {
                        taxAmount = lineTotal.PercentageAmount(taxRate, request.CurrencyCode, currencyService);
                    }
                }
            }

            lineResults.Add(new LineTaxResult
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                TaxRate = taxRate,
                TaxAmount = taxAmount,
                IsTaxable = isTaxable,
                TaxJurisdiction = string.IsNullOrWhiteSpace(stateCode)
                    ? countryCode
                    : $"{countryCode}-{stateCode}"
            });
        }

        var shippingTax = 0m;
        if (request.ShippingAmount > 0)
        {
            shippingTax = await CalculateShippingTaxAsync(
                request,
                lineResults,
                countryCode,
                stateCode,
                cancellationToken);
        }

        var totalTax = currencyService.Round(lineResults.Sum(r => r.TaxAmount) + shippingTax, request.CurrencyCode);

        return TaxCalculationResult.Successful(
            totalTax: totalTax,
            lineResults: lineResults,
            shippingTax: shippingTax);
    }

    public override async Task<ShippingTaxConfigurationResult> GetShippingTaxConfigurationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return ShippingTaxConfigurationResult.NotTaxed();
        }

        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        var normalizedState = string.IsNullOrWhiteSpace(stateCode) ? null : stateCode.Trim().ToUpperInvariant();

        var shippingOverride = await taxService.GetShippingTaxOverrideAsync(
            normalizedCountry,
            normalizedState,
            cancellationToken);

        if (shippingOverride != null)
        {
            if (!shippingOverride.ShippingTaxGroupId.HasValue)
            {
                return ShippingTaxConfigurationResult.NotTaxed();
            }

            var overrideRate = await taxService.GetApplicableRateAsync(
                shippingOverride.ShippingTaxGroupId.Value,
                normalizedCountry,
                normalizedState,
                cancellationToken);

            return ShippingTaxConfigurationResult.FixedRate(overrideRate);
        }

        if (!GetConfigBool("isShippingTaxable", false))
        {
            return ShippingTaxConfigurationResult.NotTaxed();
        }

        var shippingTaxGroupIdStr = GetConfigValue(ShippingTaxGroupKey);
        if (!string.IsNullOrWhiteSpace(shippingTaxGroupIdStr) &&
            Guid.TryParse(shippingTaxGroupIdStr, out var shippingTaxGroupId))
        {
            var configuredRate = await taxService.GetApplicableRateAsync(
                shippingTaxGroupId,
                normalizedCountry,
                normalizedState,
                cancellationToken);

            return ShippingTaxConfigurationResult.FixedRate(configuredRate);
        }

        return ShippingTaxConfigurationResult.Proportional();
    }

    // Legacy helpers retained on the concrete manual provider for internal test compatibility.
    public async Task<bool> IsShippingTaxedForLocationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken = default)
    {
        var config = await GetShippingTaxConfigurationAsync(countryCode, stateCode, cancellationToken);
        return config.Mode != ShippingTaxMode.NotTaxed;
    }

    // Legacy helper retained on the concrete manual provider for internal test compatibility.
    public async Task<decimal?> GetShippingTaxRateForLocationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken = default)
    {
        var config = await GetShippingTaxConfigurationAsync(countryCode, stateCode, cancellationToken);
        return config.Mode == ShippingTaxMode.FixedRate ? config.Rate : null;
    }

    private async Task<decimal> CalculateShippingTaxAsync(
        TaxCalculationRequest request,
        List<LineTaxResult> lineResults,
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken)
    {
        var shippingConfiguration = await GetShippingTaxConfigurationAsync(
            countryCode,
            stateCode,
            cancellationToken);

        if (shippingConfiguration.Mode == ShippingTaxMode.NotTaxed)
        {
            return 0m;
        }

        if (shippingConfiguration.Mode == ShippingTaxMode.FixedRate &&
            shippingConfiguration.Rate.HasValue)
        {
            if (request.ShippingPricesIncludeTax)
            {
                var rate = shippingConfiguration.Rate.Value;
                if (rate <= 0m)
                {
                    return 0m;
                }

                var netShipping = currencyService.Round(request.ShippingAmount / (1m + (rate / 100m)), request.CurrencyCode);
                return currencyService.Round(request.ShippingAmount - netShipping, request.CurrencyCode);
            }

            return request.ShippingAmount.PercentageAmount(
                shippingConfiguration.Rate.Value,
                request.CurrencyCode,
                currencyService);
        }

        return CalculateProportionalShippingTax(request, lineResults);
    }

    private decimal CalculateProportionalShippingTax(
        TaxCalculationRequest request,
        List<LineTaxResult> lineResults)
    {
        // Include all goods (standard, reduced, zero-rated, and exempt) in proportional denominator
        // for UK/EU VAT compliance and parity with TaxCalculationService.
        var goodsGrossTotal = request.LineItems
            .Sum(li => currencyService.Round(li.Amount * li.Quantity, request.CurrencyCode));

        var lineItemTax = lineResults.Sum(r => r.TaxAmount);
        var includedTax = request.LineItems
            .Zip(lineResults, (item, result) => item.PricesIncludeTax ?? request.PricesIncludeTax ? result.TaxAmount : 0m)
            .Sum();
        var goodsNetSubtotal = Math.Max(0m, goodsGrossTotal - includedTax);

        if (request.ShippingPricesIncludeTax)
        {
            if (goodsNetSubtotal <= 0m || lineItemTax <= 0m)
            {
                return 0m;
            }

            var weightedRateRatio = lineItemTax / goodsNetSubtotal;
            var netShipping = currencyService.Round(request.ShippingAmount / (1m + weightedRateRatio), request.CurrencyCode);
            return currencyService.Round(request.ShippingAmount - netShipping, request.CurrencyCode);
        }

        return taxCalculationService.CalculateProportionalShippingTax(
            request.ShippingAmount,
            lineItemTax,
            goodsNetSubtotal,
            request.CurrencyCode);
    }
}
