using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// Member-authenticated storefront self-service portal API (/api/merchello/account/*).
/// Intentionally omits [Authorize] so headless/SPA callers receive 401 JSON instead of HTML login redirects.
/// </summary>
[ApiController]
[Route("api/merchello/account")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class CustomerAccountApiController(
    IMemberManager memberManager,
    ICustomerService customerService,
    ICustomerAccountService customerAccountService,
    ICustomerAddressService customerAddressService,
    ISavedPaymentMethodService? savedPaymentMethodService = null,
    IDigitalProductService? digitalProductService = null,
    ISubscriptionService? subscriptionService = null,
    IOptions<MerchelloSettings>? settings = null,
    IStoreContext? storeContext = null) : ControllerBase
{
    [HttpGet("profile")]
    [ProducesResponseType<CustomerProfileDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetProfile(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var profile = await customerAccountService.GetProfileAsync(customer.Id, ct);
        return profile == null ? NotFound() : Ok(profile);
    }

    [HttpPut("profile")]
    [ProducesResponseType<CustomerProfileDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateProfile([FromBody] UpdateCustomerProfileDto dto, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var result = await customerAccountService.UpdateProfileAsync(customer.Id, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to update profile." });
        }

        return Ok(result.ResultObject);
    }

    [HttpGet("orders")]
    [ProducesResponseType<CustomerOrderHistoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetOrders(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var history = await customerAccountService.GetOrderHistoryAsync(customer.Id, page, pageSize, ct);
        return Ok(history);
    }

    [HttpGet("orders/{id:guid}")]
    [ProducesResponseType<CustomerOrderDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderDetail(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var detail = await customerAccountService.GetOrderDetailAsync(customer.Id, id, ct);
        return detail == null ? NotFound() : Ok(detail);
    }

    [HttpPost("orders/{id:guid}/reorder")]
    [ProducesResponseType<CustomerReorderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reorder(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var result = await customerAccountService.ReorderAsync(customer.Id, id, ct);
        if (!result.Success && string.Equals(result.Message, "Order not found.", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        if (result.Success && result.BasketId.HasValue && result.BasketId.Value != Guid.Empty)
        {
            Response.Cookies.Append(
                StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext),
                result.BasketId.Value.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    settings?.Value.Cookies,
                    HttpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(30),
                    httpOnly: true));
        }

        return Ok(result);
    }

    [HttpGet("addresses")]
    [ProducesResponseType<List<CustomerAddressDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAddresses(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var addresses = await customerAddressService.GetByCustomerIdAsync(customer.Id, ct);
        return Ok(addresses);
    }

    [HttpGet("addresses/{id:guid}")]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAddress(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var address = await customerAddressService.GetByIdAsync(customer.Id, id, ct);
        return address == null ? NotFound() : Ok(address);
    }

    [HttpPost("addresses")]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateAddress([FromBody] CreateCustomerAddressDto dto, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var result = await customerAddressService.CreateAsync(customer.Id, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to save address." });
        }

        return CreatedAtAction(nameof(GetAddress), new { id = result.ResultObject.Id }, result.ResultObject);
    }

    [HttpPut("addresses/{id:guid}")]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateAddress(Guid id, [FromBody] UpdateCustomerAddressDto dto, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var result = await customerAddressService.UpdateAsync(customer.Id, id, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var msg = result.Messages.FirstOrDefault()?.Message ?? "Unable to update address.";
            if (msg.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }

            return BadRequest(new { error = msg });
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("addresses/{id:guid}/set-default")]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetDefaultAddress(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var result = await customerAddressService.SetDefaultAsync(customer.Id, id, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return NotFound();
        }

        return Ok(result.ResultObject);
    }

    [HttpDelete("addresses/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAddress(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var deleted = await customerAddressService.DeleteAsync(customer.Id, id, ct);
        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("gift-cards")]
    [ProducesResponseType<List<CustomerGiftCardSummaryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetGiftCards(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var cards = await customerAccountService.GetGiftCardsAsync(customer.Id, customer.Email, ct);
        return Ok(cards);
    }

    [HttpGet("downloads")]
    [ProducesResponseType<List<DownloadLinkDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetDownloads(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (digitalProductService == null)
        {
            return Ok(new List<DownloadLinkDto>());
        }

        var links = await digitalProductService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters
        {
            CustomerId = customer.Id
        }, ct);

        var now = DateTime.UtcNow;
        var dtos = links.Select(l => new DownloadLinkDto
        {
            Id = l.Id,
            FileName = l.FileName,
            DownloadUrl = $"/api/merchello/downloads/{l.Token}",
            ExpiresUtc = l.ExpiresUtc,
            ProductName = l.FileName,
            MaxDownloads = l.MaxDownloads,
            DownloadCount = l.DownloadCount,
            RemainingDownloads = l.MaxDownloads.HasValue ? Math.Max(0, l.MaxDownloads.Value - l.DownloadCount) : null,
            LastDownloadUtc = l.LastDownloadUtc,
            IsExpired = l.ExpiresUtc.HasValue && l.ExpiresUtc.Value <= now,
            IsDownloadLimitReached = l.MaxDownloads.HasValue && l.DownloadCount >= l.MaxDownloads.Value
        }).ToList();

        return Ok(dtos);
    }

    [HttpGet("payment-methods")]
    [ProducesResponseType<List<StorefrontSavedMethodDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPaymentMethods(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (savedPaymentMethodService == null)
        {
            return Ok(new List<StorefrontSavedMethodDto>());
        }

        var methods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(customer.Id, ct);
        var now = DateTime.UtcNow;
        var dtos = methods.Select(m => new StorefrontSavedMethodDto
        {
            Id = m.Id,
            ProviderAlias = m.ProviderAlias,
            MethodType = m.MethodType,
            CardBrand = m.CardBrand,
            Last4 = m.Last4,
            ExpiryFormatted = m.ExpiryMonth.HasValue && m.ExpiryYear.HasValue
                ? $"{m.ExpiryMonth.Value:D2}/{m.ExpiryYear.Value % 100:D2}"
                : null,
            IsExpired = m.ExpiryMonth.HasValue && m.ExpiryYear.HasValue &&
                (m.ExpiryYear.Value < now.Year || (m.ExpiryYear.Value == now.Year && m.ExpiryMonth.Value < now.Month)),
            DisplayLabel = m.DisplayLabel,
            IsDefault = m.IsDefault
        }).ToList();

        return Ok(dtos);
    }

    // =========================================================================
    // Customer Self-Service Subscriptions (P5.1)
    // =========================================================================

    [HttpGet("subscriptions")]
    [ProducesResponseType<List<SubscriptionListItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSubscriptions(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return Ok(new List<SubscriptionListItemDto>());

        var subs = await subscriptionService.GetByCustomerAsync(customer.Id, ct);
        return Ok(subs);
    }

    [HttpGet("subscriptions/{id:guid}")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubscription(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return NotFound();

        var detail = await subscriptionService.GetDetailByIdAsync(id, ct);
        if (detail == null || detail.CustomerId != customer.Id) return NotFound();
        return Ok(detail);
    }

    [HttpPost("subscriptions/{id:guid}/cancel")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelSubscription(Guid id, [FromBody] CancelSubscriptionDto? dto = null, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return NotFound();

        var existing = await subscriptionService.GetByIdAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var res = await subscriptionService.CancelAsync(id, dto?.CancelAtPeriodEnd ?? true, dto?.Reason, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to cancel subscription." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPost("subscriptions/{id:guid}/pause")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PauseSubscription(Guid id, [FromBody] PauseSubscriptionDto? dto = null, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return NotFound();

        var existing = await subscriptionService.GetByIdAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var res = await subscriptionService.PauseAsync(id, dto?.ResumeAtUtc, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to pause subscription." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPost("subscriptions/{id:guid}/resume")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResumeSubscription(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return NotFound();

        var existing = await subscriptionService.GetByIdAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var res = await subscriptionService.ResumeAsync(id, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to resume subscription." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPost("subscriptions/{id:guid}/portal")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateSubscriptionPortalSession(Guid id, [FromBody] CreatePortalSessionDto? dto = null, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (subscriptionService == null) return NotFound();

        var existing = await subscriptionService.GetByIdAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var defaultReturnUrl = $"{Request.Scheme}://{Request.Host}/account";
        var returnUrl = ResolveSafeSameOriginReturnUrl(dto?.ReturnUrl, defaultReturnUrl);
        var res = await subscriptionService.CreateCustomerPortalUrlAsync(id, returnUrl, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to open billing portal." });
        return Ok(new { url = res.ResultObject });
    }

    private string ResolveSafeSameOriginReturnUrl(string? candidate, string fallback)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return fallback;
        }

        var trimmed = candidate.Trim();
        if (trimmed.StartsWith("/", StringComparison.Ordinal) &&
            !trimmed.StartsWith("//", StringComparison.Ordinal) &&
            !trimmed.StartsWith("/\\", StringComparison.Ordinal) &&
            (Url == null || Url.IsLocalUrl(trimmed)))
        {
            return $"{Request.Scheme}://{Request.Host}{trimmed}";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase) &&
            (!Request.Host.Port.HasValue || uri.Port == Request.Host.Port.Value))
        {
            return uri.ToString();
        }

        return fallback;
    }

    private async Task<Customer?> GetCurrentCustomerAsync(CancellationToken ct)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return null;
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        return customer is { IsAnonymized: false } ? customer : null;
    }
}
