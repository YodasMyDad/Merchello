using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Asks the shipping provider of an option whether it can deliver on a date and what that costs. Used when the shopper
/// chooses the date and again when the invoice is created.
/// </summary>
internal static class ProviderDeliveryDateCheck
{
    /// <summary>
    /// When the provider fails or takes too long, the answer it gave before for the same date, option, basket and address
    /// still counts. Without one the answer is <see cref="ProviderDeliveryDateAnswer.Unknown"/>. Never take that for a yes:
    /// the store would lose the surcharge, or promise a date that nobody can deliver on.
    /// </summary>
    public static async Task<ProviderDeliveryDateAnswer> AskAsync(
        IShippingProviderManager? providerManager,
        ProviderDeliveryDateQuestion question,
        MerchelloSettings settings,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var option = question.Option;
        var address = question.Session.ShippingAddress;
        var noObjection = new ProviderDeliveryDateAnswer(IsKnown: true, IsAvailable: true, 0m);
        if (providerManager == null || string.IsNullOrWhiteSpace(option.ProviderKey))
        {
            return noObjection;
        }

        using var deadline = CarrierDeadline.Start(settings, cancellationToken);
        try
        {
            var provider = (await providerManager.GetProviderAsync(option.ProviderKey, requireEnabled: false, deadline.Token))?.Provider;
            if (provider == null)
            {
                return noObjection;
            }

            // Basket amounts and option costs are in the store currency, and so is the surcharge.
            var request = new ShippingQuoteRequest
            {
                BasketId = question.Basket.Id,
                CountryCode = address.CountryCode ?? string.Empty,
                RegionCode = address.CountyState?.RegionCode,
                PostalCode = address.PostalCode,
                City = address.TownCity,
                DestinationAddress = address,
                CurrencyCode = question.StoreCurrencyCode,
                ItemsSubtotal = question.Basket.SubTotal
            };
            var serviceLevel = new ShippingServiceLevel
            {
                ServiceCode = option.ServiceCode ?? option.SelectionKey,
                ServiceName = option.ServiceName ?? option.Name,
                TotalCost = option.Cost,
                CurrencyCode = question.StoreCurrencyCode
            };

            if (!await provider.ValidateDeliveryDateAsync(request, serviceLevel, question.Date, deadline.Token))
            {
                return new ProviderDeliveryDateAnswer(IsKnown: true, IsAvailable: false, 0m);
            }

            var surcharge = await provider.CalculateDeliveryDateSurchargeAsync(request, serviceLevel, question.Date, deadline.Token);
            return noObjection with { Surcharge = Math.Max(0m, surcharge) };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex,
                    "Shipping provider {ProviderKey} did not check a delivery date within the time set in Merchello:CarrierQuoteTimeoutSeconds ({TimeoutSeconds} seconds)",
                    option.ProviderKey,
                    CarrierDeadline.GetSeconds(settings));
            }
            else
            {
                logger.LogWarning(ex, "Shipping provider {ProviderKey} could not check a delivery date", option.ProviderKey);
            }

            return GetEarlierAnswer(question);
        }
    }

    private static ProviderDeliveryDateAnswer GetEarlierAnswer(ProviderDeliveryDateQuestion question) =>
        question.Session.QuotedShippingCosts.TryGetValue(question.GroupId, out var quoted) &&
        quoted.DeliveryDate == question.Date &&
        quoted.DeliveryDateSurcharge is { } surcharge &&
        quoted.IsValidFor(question.Option.SelectionKey, question.BasketFingerprint)
            ? new ProviderDeliveryDateAnswer(IsKnown: true, IsAvailable: true, surcharge)
            : ProviderDeliveryDateAnswer.Unknown;
}
