using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Tax.Services;

public class TaxOrchestrationService(
    ITaxProviderManager taxProviderManager,
    ILogger<TaxOrchestrationService> logger,
    ICurrencyService? currencyService = null) : ITaxOrchestrationService
{
    public async Task<TaxOrchestrationResult> CalculateAsync(
        TaxOrchestrationRequest request,
        CancellationToken cancellationToken = default)
    {
        var activeProvider = await taxProviderManager.GetActiveProviderAsync(cancellationToken);
        if (activeProvider?.Provider == null)
        {
            if (await taxProviderManager.HasFailedActiveProviderAsync(cancellationToken))
            {
                logger.LogError(
                    "Active tax provider is configured in the database but failed to load or decrypt. AllowEstimate={AllowEstimate}.",
                    request.AllowEstimate);

                if (!request.AllowEstimate)
                {
                    return TaxOrchestrationResult.Failure(
                        "Configured tax provider failed to load or decrypt. Tax calculation cannot proceed.");
                }

                return TaxOrchestrationResult.Centralized(
                    isEstimated: true,
                    estimationReason: "ProviderUnavailable",
                    warnings:
                    [
                        "Configured tax provider is unavailable. Falling back to estimated tax."
                    ]);
            }

            return TaxOrchestrationResult.Centralized();
        }

        var providerAlias = activeProvider.Metadata.Alias;
        if (string.Equals(providerAlias, "manual", StringComparison.OrdinalIgnoreCase))
        {
            return TaxOrchestrationResult.Centralized(providerAlias: providerAlias);
        }

        // When Origin-based tax calculation is configured and an OriginAddress is supplied,
        // evaluate tax against the origin warehouse/store address rather than the destination.
        var effectiveTaxAddress = request.TaxCalculationSource == TaxCalculationSource.Origin &&
                                  !string.IsNullOrWhiteSpace(request.OriginAddress?.CountryCode)
            ? request.OriginAddress
            : !string.IsNullOrWhiteSpace(request.ShippingAddress?.CountryCode)
                ? request.ShippingAddress
                : (!string.IsNullOrWhiteSpace(request.BillingAddress?.CountryCode)
                    ? request.BillingAddress
                    : null);

        if (effectiveTaxAddress == null)
        {
            return TaxOrchestrationResult.Centralized(
                providerAlias: providerAlias,
                isEstimated: request.AllowEstimate,
                estimationReason: request.AllowEstimate ? "ShippingAddressMissing" : null,
                warnings:
                [
                    request.AllowEstimate
                        ? "Tax is estimated because shipping address is incomplete."
                        : "Shipping address is incomplete. Falling back to centralized tax calculation."
                ]);
        }

        var providerRequest = new TaxCalculationRequest
        {
            ShippingAddress = effectiveTaxAddress,
            BillingAddress = request.BillingAddress,
            OriginAddress = request.OriginAddress,
            CurrencyCode = request.CurrencyCode,
            LineItems = request.LineItems,
            ShippingAmount = request.ShippingAmount,
            CustomerId = request.CustomerId,
            CustomerEmail = request.CustomerEmail,
            IsTaxExempt = request.IsTaxExempt,
            TaxExemptionNumber = request.TaxExemptionNumber,
            TransactionDate = request.TransactionDate,
            ReferenceNumber = request.ReferenceNumber,
            IsEstimate = request.AllowEstimate,
            PricesIncludeTax = request.PricesIncludeTax,
            ShippingPricesIncludeTax = request.ShippingPricesIncludeTax,
            HomeTaxRate = request.HomeTaxRate,
            HomeTaxRatesByGroup = request.HomeTaxRatesByGroup,
            ExtendedData = request.ExtendedData
        };

        TaxCalculationResult providerResult;
        try
        {
            var isMixed = providerRequest.LineItems.Any(li => IncludesTax(li, providerRequest) != providerRequest.PricesIncludeTax);
            providerResult = isMixed || request.RebuildLineItems != null
                ? await CalculateMixedAsync(
                    activeProvider.Provider,
                    providerRequest,
                    removeTaxFromPrices: isMixed && !activeProvider.Metadata.SupportsMixedTaxInclusion,
                    request.RebuildLineItems,
                    cancellationToken)
                : await activeProvider.Provider.CalculateOrderTaxAsync(providerRequest, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tax provider '{ProviderAlias}' threw during tax calculation.", providerAlias);

            if (!request.AllowEstimate)
            {
                return TaxOrchestrationResult.Failure(
                    $"Authoritative tax calculation failed for provider '{providerAlias}'.",
                    providerAlias);
            }

            return TaxOrchestrationResult.Centralized(
                providerAlias: providerAlias,
                isEstimated: true,
                estimationReason: "ProviderUnavailable",
                warnings:
                [
                    $"Provider '{providerAlias}' is unavailable. Falling back to estimated tax."
                ]);
        }

        if (providerResult.Success)
        {
            return TaxOrchestrationResult.Provider(providerAlias, providerResult);
        }

        logger.LogWarning(
            "Tax provider '{ProviderAlias}' returned unsuccessful result: {ErrorMessage}",
            providerAlias,
            providerResult.ErrorMessage);

        if (!request.AllowEstimate)
        {
            return TaxOrchestrationResult.Failure(
                providerResult.ErrorMessage ?? "Authoritative tax calculation failed.",
                providerAlias);
        }

        return TaxOrchestrationResult.Centralized(
            providerAlias: providerAlias,
            isEstimated: true,
            estimationReason: "ProviderUnavailable",
            warnings:
            [
                providerResult.ErrorMessage ?? "Provider tax calculation failed. Falling back to estimate."
            ]);
    }

    /// <summary>
    /// Sends an order that holds both kinds of price. A provider that takes only one kind gets every line without tax.
    /// The buyer pays the price that includes tax, and discounts are shared out by prices with tax, so both depend on
    /// the rates. When the provider's rates are not the ones we used, the request is sent once more with the provider's.
    /// </summary>
    private async Task<TaxCalculationResult> CalculateMixedAsync(
        ITaxProvider provider,
        TaxCalculationRequest request,
        bool removeTaxFromPrices,
        Func<IReadOnlyCollection<LineTaxResult>, List<TaxableLineItem>>? rebuildLineItems,
        CancellationToken cancellationToken)
    {
        var expectedRates = request.LineItems.Select(li => ResolveHomeRate(li, request)).ToList();
        var result = await provider.CalculateOrderTaxAsync(
            removeTaxFromPrices ? BuildRequestWithoutTax(request, request.LineItems, expectedRates) : request,
            cancellationToken);
        if (!result.Success)
        {
            return result;
        }

        var actualRates = request.LineItems
            .Select((li, index) => FindLineResult(li, index, request, result)?.TaxRate ?? expectedRates[index])
            .ToList();
        var hasOtherRate = removeTaxFromPrices && request.LineItems
            .Where((li, index) => li.IsTaxable && IncludesTax(li, request) && actualRates[index] != expectedRates[index])
            .Any();
        var lineItems = rebuildLineItems?.Invoke(result.LineResults) ?? request.LineItems;
        var hasOtherAmount = !lineItems.Select(li => li.Amount).SequenceEqual(request.LineItems.Select(li => li.Amount));
        if (!hasOtherRate && !hasOtherAmount)
        {
            return result;
        }

        return await provider.CalculateOrderTaxAsync(
            removeTaxFromPrices
                ? BuildRequestWithoutTax(request, lineItems, actualRates)
                : BuildRequest(request, lineItems, request.PricesIncludeTax),
            cancellationToken);
    }

    private static bool IncludesTax(TaxableLineItem lineItem, TaxCalculationRequest request) =>
        lineItem.PricesIncludeTax ?? request.PricesIncludeTax;

    private static decimal ResolveHomeRate(TaxableLineItem lineItem, TaxCalculationRequest request) =>
        lineItem.TaxGroupId.HasValue && request.HomeTaxRatesByGroup?.TryGetValue(lineItem.TaxGroupId.Value, out var groupRate) == true
            ? groupRate
            : request.HomeTaxRate ?? 0m;

    private static LineTaxResult? FindLineResult(
        TaxableLineItem lineItem,
        int index,
        TaxCalculationRequest request,
        TaxCalculationResult result)
    {
        if (lineItem.LineItemId.HasValue &&
            result.LineResults.FirstOrDefault(r => r.LineItemId == lineItem.LineItemId) is { } matchById)
        {
            return matchById;
        }

        return result.LineResults.Count == request.LineItems.Count &&
               string.Equals(result.LineResults[index].Sku, lineItem.Sku, StringComparison.OrdinalIgnoreCase)
            ? result.LineResults[index]
            : result.LineResults.FirstOrDefault(r => string.Equals(r.Sku, lineItem.Sku, StringComparison.OrdinalIgnoreCase));
    }

    private TaxCalculationRequest BuildRequestWithoutTax(TaxCalculationRequest request, List<TaxableLineItem> lineItems, List<decimal> rates) =>
        BuildRequest(
            request,
            lineItems.Select((li, index) => new TaxableLineItem
            {
                LineItemId = li.LineItemId,
                Sku = li.Sku,
                Name = li.Name,
                Amount = li.IsTaxable && li.Quantity > 0 && rates[index] > 0m && IncludesTax(li, request)
                    ? Round(li.Amount * li.Quantity / (1m + (rates[index] / 100m)), request.CurrencyCode) / li.Quantity
                    : li.Amount,
                Quantity = li.Quantity,
                TaxGroupId = li.TaxGroupId,
                TaxCode = li.TaxCode,
                IsTaxable = li.IsTaxable,
                ExtendedData = li.ExtendedData,
                PricesIncludeTax = false
            }).ToList(),
            pricesIncludeTax: false);

    private static TaxCalculationRequest BuildRequest(TaxCalculationRequest request, List<TaxableLineItem> lineItems, bool pricesIncludeTax) => new()
    {
        ShippingAddress = request.ShippingAddress,
        BillingAddress = request.BillingAddress,
        OriginAddress = request.OriginAddress,
        CurrencyCode = request.CurrencyCode,
        LineItems = lineItems,
        ShippingAmount = request.ShippingAmount,
        CustomerId = request.CustomerId,
        CustomerEmail = request.CustomerEmail,
        IsTaxExempt = request.IsTaxExempt,
        TaxExemptionNumber = request.TaxExemptionNumber,
        TransactionDate = request.TransactionDate,
        ReferenceNumber = request.ReferenceNumber,
        IsEstimate = request.IsEstimate,
        PricesIncludeTax = pricesIncludeTax,
        ShippingPricesIncludeTax = request.ShippingPricesIncludeTax,
        HomeTaxRate = request.HomeTaxRate,
        HomeTaxRatesByGroup = request.HomeTaxRatesByGroup,
        ExtendedData = request.ExtendedData
    };

    private decimal Round(decimal amount, string currencyCode) =>
        currencyService?.Round(amount, currencyCode) ?? amount;
}
