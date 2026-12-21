using Merchello.Core.Settings.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Tax.Services;

public class TaxOrchestrationService(
    ITaxProviderManager taxProviderManager,
    ILogger<TaxOrchestrationService> logger) : ITaxOrchestrationService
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
            providerResult = await activeProvider.Provider.CalculateOrderTaxAsync(providerRequest, cancellationToken);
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
}
