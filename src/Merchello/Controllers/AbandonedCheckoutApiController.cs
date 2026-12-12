using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Email.Dtos;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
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
    private readonly IMerchelloNotificationPublisher _notificationPublisher = notificationPublisher;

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
            Page = Math.Max(1, page),
            PageSize = Math.Clamp(pageSize, 1, 200),
            Search = search,
            FromDate = fromDate,
            ToDate = toDate,
            OrderBy = ParseOrderBy(orderBy),
            Descending = descending
        };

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
        _ = _notificationPublisher;
        var checkout = await abandonedCheckoutService.GetDetailByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var maxRecoveryEmails = runtimeSettings != null
            ? Math.Clamp(runtimeSettings.AbandonedCheckout.MaxRecoveryEmails, 0, 3)
            : 3;

        var dto = MapToDetailDto(checkout, maxRecoveryEmails);

        dto.BillingAddress = ExtractAddressFromExtendedData(checkout.ExtendedData, "BillingAddressJson");
        dto.ShippingAddress = ExtractAddressFromExtendedData(checkout.ExtendedData, "ShippingAddressJson");

        // Map line items from live basket if it still exists, otherwise fall back to stored snapshot.
        if (checkout.Basket?.LineItems != null &&
            checkout.Basket.LineItems.Any(li => li.LineItemType is LineItemType.Product or LineItemType.Custom))
        {
            var storeCurrencyCode = runtimeSettings?.Merchello.StoreCurrencyCode
                ?? merchelloSettings?.Value.StoreCurrencyCode
                ?? "USD";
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
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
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
                        ImageUrl = imageUrl
                    };
                }).ToList();
        }
        else
        {
            var snapshots = AbandonedCheckoutService.DeserializeLineItemSnapshots(checkout.ExtendedData);
            dto.LineItems = snapshots.Select(s => new AbandonedCheckoutLineItemDto
            {
                Id = s.Id,
                ProductId = s.ProductId,
                Sku = s.Sku,
                Name = s.Name,
                ProductRootName = s.ProductRootName,
                SelectedOptions = s.SelectedOptions,
                Quantity = s.Quantity,
                UnitPrice = s.UnitPrice,
                LineTotal = s.LineTotal,
                FormattedUnitPrice = s.FormattedUnitPrice,
                FormattedLineTotal = s.FormattedLineTotal,
                ImageUrl = s.ImageUrl
            }).ToList();
        }

        // Include existing valid recovery link without mutating DB state or rotating token
        if (checkout.Status is AbandonedCheckoutStatus.Abandoned or AbandonedCheckoutStatus.Recovered &&
            checkout.BasketId.HasValue &&
            !string.IsNullOrWhiteSpace(checkout.RecoveryToken) &&
            checkout.RecoveryTokenExpiresUtc.HasValue &&
            checkout.RecoveryTokenExpiresUtc.Value > DateTime.UtcNow)
        {
            var existingLinkTask = abandonedCheckoutService.GetExistingRecoveryLinkAsync(id, ct);
            dto.RecoveryLink = existingLinkTask != null ? await existingLinkTask : null;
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
    /// Gets the existing valid recovery link for an abandoned checkout without rotating its token.
    /// </summary>
    [HttpGet("abandoned-checkouts/{id:guid}/recovery-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<RegenerateRecoveryLinkResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetRecoveryLink(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        if (checkout.Status is AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired)
        {
            return BadRequest(new { message = $"Recovery links are not available for {checkout.Status.ToString().ToLowerInvariant()} checkouts." });
        }

        if (!checkout.BasketId.HasValue)
        {
            return BadRequest(new { message = "The basket for this checkout no longer exists." });
        }

        var existingLinkTask = abandonedCheckoutService.GetExistingRecoveryLinkAsync(id, ct);
        var recoveryLink = existingLinkTask != null ? await existingLinkTask : null;
        if (string.IsNullOrEmpty(recoveryLink))
        {
            return NotFound(new { message = "No active recovery link exists for this checkout. Regenerate the link to issue a new token." });
        }

        return Ok(new RegenerateRecoveryLinkResultDto { RecoveryLink = recoveryLink });
    }

    /// <summary>
    /// Gets email delivery history for an abandoned checkout.
    /// </summary>
    [HttpGet("abandoned-checkouts/{id:guid}/deliveries")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<EmailDeliveryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDeliveries(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        var deliveries = await abandonedCheckoutService.GetDeliveriesForCheckoutAsync(id, ct);
        return Ok(deliveries);
    }

    /// <summary>
    /// Manually triggers the next recovery email for an abandoned checkout.
    /// </summary>
    [HttpPost("abandoned-checkouts/{id:guid}/resend-email")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ResendRecoveryEmailResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResendRecoveryEmail(Guid id, CancellationToken ct)
    {
        var result = await abandonedCheckoutService.ResendRecoveryEmailAsync(id, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to resend recovery email.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { success = false, message });
            }

            return BadRequest(new { success = false, message });
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Regenerates (rotates) the recovery link token for an abandoned checkout.
    /// </summary>
    [HttpPost("abandoned-checkouts/{id:guid}/regenerate-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<RegenerateRecoveryLinkResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RegenerateRecoveryLink(Guid id, CancellationToken ct)
    {
        var checkout = await abandonedCheckoutService.GetByIdAsync(id, ct);
        if (checkout == null)
        {
            return NotFound();
        }

        if (checkout.Status is AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired)
        {
            return BadRequest(new { message = $"Cannot regenerate recovery link for a {checkout.Status.ToString().ToLowerInvariant()} checkout." });
        }

        if (!checkout.BasketId.HasValue)
        {
            return BadRequest(new { message = "Cannot regenerate recovery link because the basket no longer exists." });
        }

        var recoveryLink = await abandonedCheckoutService.GenerateRecoveryLinkAsync(id, forceRegenerate: true, ct);
        return Ok(new RegenerateRecoveryLinkResultDto { RecoveryLink = recoveryLink });
    }

    /// <summary>
    /// Manually expires/dismisses an abandoned checkout and revokes its recovery token.
    /// </summary>
    [HttpPost("abandoned-checkouts/{id:guid}/expire")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExpireAbandonedCheckout(Guid id, CancellationToken ct)
    {
        var result = await abandonedCheckoutService.ExpireAsync(id, ct);
        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to expire abandoned checkout.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { success = false, message });
            }

            return BadRequest(new { success = false, message });
        }

        return Ok(new { success = true, message = "Abandoned checkout marked as expired." });
    }

    private static AbandonedCheckoutOrderBy ParseOrderBy(string orderBy)
    {
        return orderBy.ToLowerInvariant() switch
        {
            "dateabandoned" => AbandonedCheckoutOrderBy.DateAbandoned,
            "lastactivity" => AbandonedCheckoutOrderBy.LastActivity,
            "total" => AbandonedCheckoutOrderBy.Total,
            "email" => AbandonedCheckoutOrderBy.Email,
            _ => AbandonedCheckoutOrderBy.DateAbandoned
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

    private AbandonedCheckoutDetailDto MapToDetailDto(AbandonedCheckout checkout, int maxRecoveryEmails)
    {
        return new AbandonedCheckoutDetailDto
        {
            Id = checkout.Id,
            BasketId = checkout.BasketId,
            CustomerId = checkout.CustomerId,
            CustomerEmail = checkout.Email,
            CustomerName = checkout.CustomerName,
            Status = checkout.Status,
            StatusDisplay = AbandonedCheckoutService.GetStatusDisplay(checkout.Status),
            StatusCssClass = AbandonedCheckoutService.GetStatusCssClass(checkout.Status),
            DateCreated = checkout.DateCreated,
            LastActivityUtc = checkout.LastActivityUtc,
            DateAbandoned = checkout.DateAbandoned,
            DateRecovered = checkout.DateRecovered,
            DateConverted = checkout.DateConverted,
            DateExpired = checkout.DateExpired,
            RecoveredInvoiceId = checkout.RecoveredInvoiceId,
            RecoveryTokenExpiresUtc = checkout.RecoveryTokenExpiresUtc,
            RecoveryEmailsSent = checkout.RecoveryEmailsSent,
            MaxRecoveryEmails = maxRecoveryEmails,
            LastRecoveryEmailSentUtc = checkout.LastRecoveryEmailSentUtc,
            AcceptsMarketing = checkout.AcceptsMarketing,
            IsUnsubscribed = checkout.IsUnsubscribed,
            DateUnsubscribedUtc = checkout.DateUnsubscribedUtc,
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
}
