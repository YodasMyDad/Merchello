using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing abandoned checkouts in the backoffice.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class AbandonedCheckoutApiController(
    IAbandonedCheckoutService abandonedCheckoutService,
    IMerchelloNotificationPublisher notificationPublisher,
    ICurrencyService currencyService,
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Gets a paginated list of abandoned checkouts.
    /// </summary>
    [HttpGet("abandoned-checkouts")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<AbandonedCheckoutPageDto>(StatusCodes.Status200OK)]
    public async Task<AbandonedCheckoutPageDto> GetAbandonedCheckouts(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string orderBy = "DateAbandoned",
        [FromQuery] bool descending = true,
        CancellationToken ct = default)
    {
        var parameters = new AbandonedCheckoutQueryParameters
        {
            Page = page,
            PageSize = pageSize,
            Search = search,
            FromDate = fromDate,
            ToDate = toDate,
            OrderBy = ParseOrderBy(orderBy),
            Descending = descending
        };

        // Parse status filter
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<AbandonedCheckoutStatus>(status, true, out var statusEnum))
        {
            parameters.Status = statusEnum;
        }

        return await abandonedCheckoutService.GetPagedAsync(parameters, ct);
    }

    /// <summary>
    /// Gets an abandoned checkout by ID.
    /// </summary>
    [HttpGet("abandoned-checkouts/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<AbandonedCheckoutDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAbandonedCheckout(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetDetailByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        // Map to detail DTO
        var dto = MapToDetailDto(checkout);

        // Extract addresses from ExtendedData snapshots
        dto.BillingAddress = ExtractAddressFromExtendedData(checkout.ExtendedData, "BillingAddressJson");
        dto.ShippingAddress = ExtractAddressFromExtendedData(checkout.ExtendedData, "ShippingAddressJson");

        // Map line items from basket (if basket still exists).
        // Basket.LineItems[].Amount is always stored in store currency, so convert to checkout.CurrencyCode when multi-currency.
        if (checkout.Basket?.LineItems != null)
        {
            var storeCurrencyCode = storeSettingsService != null
                ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode
                : merchelloSettings?.Value.StoreCurrencyCode ?? "USD";
            var targetCurrencyCode = !string.IsNullOrWhiteSpace(checkout.CurrencyCode)
                ? checkout.CurrencyCode.Trim().ToUpperInvariant()
                : storeCurrencyCode;

            var lineItemCurrencyCode = targetCurrencyCode;
            var conversionRate = 1m;
            if (!string.Equals(targetCurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                if (checkout.BasketTotalInStoreCurrency is > 0m && checkout.BasketTotal > 0m)
                {
                    conversionRate = checkout.BasketTotal / checkout.BasketTotalInStoreCurrency.Value;
                }
                else if (exchangeRateCache != null)
                {
                    var liveRate = await exchangeRateCache.GetRateAsync(storeCurrencyCode, targetCurrencyCode, ct);
                    if (liveRate is > 0m)
                    {
                        conversionRate = liveRate.Value;
                    }
                    else
                    {
                        lineItemCurrencyCode = storeCurrencyCode;
                    }
                }
                else
                {
                    lineItemCurrencyCode = storeCurrencyCode;
                }
            }

            dto.LineItems = checkout.Basket.LineItems
                .Where(li => li.LineItemType == LineItemType.Product)
                .Select(li =>
                {
                    var unitPrice = conversionRate == 1m
                        ? currencyService.Round(li.Amount, lineItemCurrencyCode)
                        : currencyService.Round(li.Amount * conversionRate, lineItemCurrencyCode);
                    var lineTotal = currencyService.Round(li.Quantity * unitPrice, lineItemCurrencyCode);
                    var imageUrl = li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ImageUrl, out var imgVal)
                        ? imgVal.UnwrapJsonElement()?.ToString()
                        : null;

                    return new AbandonedCheckoutLineItemDto
                    {
                        Id = li.Id,
                        ProductId = li.ProductId,
                        Sku = li.Sku,
                        Name = li.Name,
                        ProductRootName = li.GetProductRootName(),
                        SelectedOptions = li.GetSelectedOptions()
                            .Select(o => new SelectedOptionDto { OptionName = o.OptionName, ValueName = o.ValueName })
                            .ToList(),
                        Quantity = li.Quantity,
                        UnitPrice = unitPrice,
                        LineTotal = lineTotal,
                        FormattedUnitPrice = currencyService.FormatAmount(unitPrice, lineItemCurrencyCode),
                        FormattedLineTotal = currencyService.FormatAmount(lineTotal, lineItemCurrencyCode),
                        ImageUrl = imageUrl,
                    };
                }).ToList();
        }

        // Generate recovery link if not expired
        if (checkout.Status == AbandonedCheckoutStatus.Abandoned &&
            (checkout.RecoveryTokenExpiresUtc == null || checkout.RecoveryTokenExpiresUtc > DateTime.UtcNow))
        {
            dto.RecoveryLink = await abandonedCheckoutService.GenerateRecoveryLinkAsync(id, ct);
        }

        return Ok(dto);
    }

    /// <summary>
    /// Gets statistics for abandoned checkouts.
    /// </summary>
    [HttpGet("abandoned-checkouts/stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrReportsRead)]
    [ProducesResponseType<AbandonedCheckoutStatsDto>(StatusCodes.Status200OK)]
    public async Task<AbandonedCheckoutStatsDto> GetStats(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        CancellationToken ct = default)
    {
        return await abandonedCheckoutService.GetStatsAsync(fromDate, toDate, ct);
    }

    /// <summary>
    /// Manually triggers a recovery email for an abandoned checkout.
    /// </summary>
    [HttpPost("abandoned-checkouts/{id:guid}/resend-email")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResendRecoveryEmail(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        if (checkout.Status != AbandonedCheckoutStatus.Abandoned)
        {
            return BadRequest(new { message = "Can only resend emails for abandoned checkouts." });
        }

        if (string.IsNullOrWhiteSpace(checkout.Email))
        {
            return BadRequest(new { message = "No email address associated with this checkout." });
        }

        // Generate recovery link
        var recoveryLink = await abandonedCheckoutService.GenerateRecoveryLinkAsync(id, ct);

        // Publish notification to trigger email
        var notification = CreateResendNotification(checkout);
        notification.AbandonedCheckoutId = checkout.Id;
        notification.BasketId = checkout.BasketId;
        notification.CustomerEmail = checkout.Email;
        notification.CustomerName = checkout.CustomerName;
        notification.BasketTotal = checkout.BasketTotal;
        notification.CurrencyCode = checkout.CurrencyCode;
        notification.CurrencySymbol = checkout.CurrencySymbol;
        notification.ItemCount = checkout.ItemCount;
        notification.FormattedTotal = FormatCheckoutTotal(checkout);
        notification.RecoveryLink = recoveryLink;
        notification.EmailSequenceNumber = Math.Min(checkout.RecoveryEmailsSent + 1, 3);

        await PublishRecoveryNotificationAsync(notification, ct);
        await abandonedCheckoutService.MarkRecoveryEmailSentAsync(checkout.Id, DateTime.UtcNow, ct);

        return Ok(new { success = true, message = "Recovery email sent." });
    }

    /// <summary>
    /// Regenerates the recovery link for an abandoned checkout.
    /// </summary>
    [HttpPost("abandoned-checkouts/{id:guid}/regenerate-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<RegenerateRecoveryLinkResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RegenerateRecoveryLink(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        var recoveryLink = await abandonedCheckoutService.GenerateRecoveryLinkAsync(id, forceRegenerate: true, ct);

        return Ok(new RegenerateRecoveryLinkResultDto { RecoveryLink = recoveryLink });
    }

    private static AbandonedCheckoutOrderBy ParseOrderBy(string orderBy)
    {
        return orderBy.ToLower() switch
        {
            "dateabandoned" => AbandonedCheckoutOrderBy.DateAbandoned,
            "lastactivity" => AbandonedCheckoutOrderBy.LastActivity,
            "total" => AbandonedCheckoutOrderBy.Total,
            "email" => AbandonedCheckoutOrderBy.Email,
            _ => AbandonedCheckoutOrderBy.DateAbandoned
        };
    }

    private static CheckoutAbandonedNotificationBase CreateResendNotification(AbandonedCheckout checkout)
    {
        return checkout.RecoveryEmailsSent switch
        {
            0 => new CheckoutAbandonedFirstNotification(),
            1 => new CheckoutAbandonedReminderNotification(),
            _ => new CheckoutAbandonedFinalNotification()
        };
    }

    private Task PublishRecoveryNotificationAsync(CheckoutAbandonedNotificationBase notification, CancellationToken ct)
    {
        return notification switch
        {
            CheckoutAbandonedFirstNotification first => notificationPublisher.PublishAsync(first, ct),
            CheckoutAbandonedReminderNotification reminder => notificationPublisher.PublishAsync(reminder, ct),
            CheckoutAbandonedFinalNotification final => notificationPublisher.PublishAsync(final, ct),
            _ => throw new InvalidOperationException(
                $"Unsupported recovery notification type: {notification.GetType().Name}")
        };
    }

    private static AddressDto? ExtractAddressFromExtendedData(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value) || value == null)
            return null;

        var json = value.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var address = JsonSerializer.Deserialize<Address>(json);
            return MapAddressToDto(address);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AddressDto? MapAddressToDto(Address? address)
    {
        if (address == null)
            return null;

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = string.IsNullOrWhiteSpace(address.CountyState?.Name)
                ? address.CountyState?.RegionCode
                : address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    private AbandonedCheckoutDetailDto MapToDetailDto(AbandonedCheckout checkout)
    {
        return new AbandonedCheckoutDetailDto
        {
            Id = checkout.Id,
            BasketId = checkout.BasketId,
            CustomerId = checkout.CustomerId,
            CustomerEmail = checkout.Email,
            CustomerName = checkout.CustomerName,
            Status = checkout.Status,
            StatusDisplay = GetStatusDisplay(checkout.Status),
            StatusCssClass = GetStatusCssClass(checkout.Status),
            DateCreated = checkout.DateCreated,
            LastActivityUtc = checkout.LastActivityUtc,
            DateAbandoned = checkout.DateAbandoned,
            DateRecovered = checkout.DateRecovered,
            DateConverted = checkout.DateConverted,
            DateExpired = checkout.DateExpired,
            RecoveredInvoiceId = checkout.RecoveredInvoiceId,
            RecoveryTokenExpiresUtc = checkout.RecoveryTokenExpiresUtc,
            RecoveryEmailsSent = checkout.RecoveryEmailsSent,
            LastRecoveryEmailSentUtc = checkout.LastRecoveryEmailSentUtc,
            BasketTotal = checkout.BasketTotal,
            FormattedTotal = FormatCheckoutTotal(checkout),
            ItemCount = checkout.ItemCount,
            CurrencyCode = checkout.CurrencyCode,
            CurrencySymbol = checkout.CurrencySymbol
        };
    }

    private string FormatCheckoutTotal(AbandonedCheckout checkout)
    {
        if (!string.IsNullOrWhiteSpace(checkout.CurrencyCode))
        {
            var formatted = currencyService.FormatAmount(checkout.BasketTotal, checkout.CurrencyCode);
            if (!string.IsNullOrEmpty(formatted))
            {
                return formatted;
            }
        }

        return $"{checkout.CurrencySymbol}{checkout.BasketTotal:N2}";
    }

    private static string GetStatusDisplay(AbandonedCheckoutStatus status)
    {
        return status switch
        {
            AbandonedCheckoutStatus.Active => "Active",
            AbandonedCheckoutStatus.Abandoned => "Abandoned",
            AbandonedCheckoutStatus.Recovered => "Recovered",
            AbandonedCheckoutStatus.Converted => "Converted",
            AbandonedCheckoutStatus.Expired => "Expired",
            _ => status.ToString()
        };
    }

    private static string GetStatusCssClass(AbandonedCheckoutStatus status)
    {
        return status switch
        {
            AbandonedCheckoutStatus.Active => "badge-default",
            AbandonedCheckoutStatus.Abandoned => "badge-warning",
            AbandonedCheckoutStatus.Recovered => "badge-info",
            AbandonedCheckoutStatus.Converted => "badge-positive",
            AbandonedCheckoutStatus.Expired => "badge-danger",
            _ => "badge-default"
        };
    }
}
