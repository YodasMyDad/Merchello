using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.AspNetCore.Cors.Infrastructure;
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
    IStoreContext? storeContext = null,
    IRateLimiter? rateLimiter = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICorsPolicyProvider? corsPolicyProvider = null,
    IOrderDocumentRenderer? orderDocumentRenderer = null,
    ICheckoutMemberService? checkoutMemberService = null,
    IReturnService? returnService = null,
    ICurrencyService? currencyService = null) : ControllerBase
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "profile", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        var result = await customerAccountService.UpdateProfileAsync(customer.Id, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to update profile." });
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("profile/resend-marketing-confirmation")]
    [ProducesResponseType<CustomerProfileDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ResendMarketingConfirmation(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "marketing-confirm-resend", 5, TimeSpan.FromMinutes(5));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        var result = await customerService.ResendMarketingConfirmationAsync(customer.Id, ct);
        if (!result.Success)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to resend confirmation email." });
        }

        var profile = await customerAccountService.GetProfileAsync(customer.Id, ct);
        return profile == null ? NotFound() : Ok(profile);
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

    [HttpGet("orders/{invoiceId:guid}/invoice-pdf")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "application/pdf")]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DownloadInvoicePdf(Guid invoiceId, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "invoice-pdf", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        if (orderDocumentRenderer == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Invoice PDF rendering is currently unavailable." });
        }

        // Enforce strict customer ownership, non-deleted status, and active store scope before rendering.
        var detail = await customerAccountService.GetOrderDetailAsync(customer.Id, invoiceId, ct);
        if (detail == null)
        {
            return NotFound();
        }

        var rendered = await orderDocumentRenderer.RenderInvoicePdfAsync(invoiceId, templateAlias: null, ct);
        if (rendered == null)
        {
            return NotFound();
        }

        if (Response != null)
        {
            Response.Headers["Cache-Control"] = "private, no-store";
        }

        return File(rendered.Content, rendered.ContentType, rendered.FileName);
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "reorder", 15, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "address-create", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "address-update", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "address-default", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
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

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "address-delete", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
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
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-cancel", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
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
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-pause", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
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
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-resume", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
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
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-portal", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        var existing = await subscriptionService.GetByIdAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var defaultReturnUrl = $"{Request.Scheme}://{Request.Host}/account";
        var returnUrl = ResolveSafeSameOriginReturnUrl(dto?.ReturnUrl, defaultReturnUrl);
        var res = await subscriptionService.CreateCustomerPortalUrlAsync(id, returnUrl, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to open billing portal." });
        return Ok(new { url = res.ResultObject });
    }

    // =========================================================================
    // Customer Self-Service Returns / RMA (Phase 5)
    // =========================================================================

    [HttpGet("returns")]
    [ProducesResponseType<List<CustomerReturnDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetReturns(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (returnService == null) return Ok(new List<CustomerReturnDto>());

        var paged = await returnService.QueryReturnsAsync(new ReturnQueryParameters
        {
            CustomerId = customer.Id,
            Page = Math.Max(1, page),
            PageSize = Math.Clamp(pageSize, 1, 100)
        }, ct);
        return Ok(paged.Items.Select(MapCustomerReturn).ToList());
    }

    [HttpGet("returns/{id:guid}")]
    [ProducesResponseType<CustomerReturnDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturn(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (returnService == null) return NotFound();

        var ret = await returnService.GetReturnAsync(id, ct);
        if (ret == null || ret.CustomerId != customer.Id) return NotFound();

        return Ok(MapCustomerReturn(ret));
    }

    [HttpGet("return-reasons")]
    [ProducesResponseType<List<ReturnReasonDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetReturnReasons(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (returnService == null) return Ok(new List<ReturnReasonDto>());

        var reasons = await returnService.GetReturnReasonsAsync(activeOnly: true, ct);
        return Ok(reasons.Select(r => new ReturnReasonDto
        {
            Id = r.Id,
            Name = r.Name,
            Description = r.Description,
            RequiresCustomerComment = r.RequiresCustomerComment,
            IsActive = r.IsActive,
            SortOrder = r.SortOrder,
            DateCreated = r.DateCreated
        }).ToList());
    }

    [HttpGet("orders/{invoiceId:guid}/return-eligibility")]
    [ProducesResponseType<CustomerReturnEligibilityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderReturnEligibility(Guid invoiceId, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (returnService == null) return NotFound();

        // Enforce strict customer ownership & active store scope before exposing order items
        var orderDetail = await customerAccountService.GetOrderDetailAsync(customer.Id, invoiceId, ct);
        if (orderDetail == null) return NotFound();

        var eligibility = await returnService.GetReturnEligibilityAsync(new GetReturnEligibilityParameters
        {
            InvoiceId = invoiceId,
            IsCustomerSelfService = true
        }, ct);
        var symbol = !string.IsNullOrWhiteSpace(eligibility.CurrencySymbol)
            ? eligibility.CurrencySymbol
            : (currencyService?.GetCurrency(eligibility.CurrencyCode).Symbol ?? "$");

        return Ok(new CustomerReturnEligibilityDto
        {
            InvoiceId = eligibility.InvoiceId,
            InvoiceNumber = eligibility.InvoiceNumber,
            IsEligible = eligibility.IsEligible,
            IneligibleReason = eligibility.IneligibleReason,
            CurrencyCode = eligibility.CurrencyCode,
            CurrencySymbol = symbol,
            PricesIncludeTax = eligibility.PricesIncludeTax,
            ReturnWindowDays = eligibility.ReturnWindowDays,
            AllowedReturnTypes = eligibility.AllowedReturnTypes,
            LineItems = eligibility.LineItems.Select(li => new CustomerReturnLineItemEligibilityDto
            {
                LineItemId = li.LineItemId,
                Sku = li.Sku,
                Name = li.Name,
                QuantityOrdered = li.QuantityOrdered,
                QuantityAlreadyReturned = li.QuantityAlreadyReturned,
                QuantityReturnable = li.QuantityReturnable,
                EffectiveRefundableUnitAmount = li.EffectiveRefundableUnitAmount,
                FormattedEffectiveRefundableUnitAmount = FormatCustomerMoney(li.EffectiveRefundableUnitAmount, symbol),
                IsEligible = li.IsEligible,
                IneligibleReason = li.IneligibleReason
            }).ToList()
        });
    }

    [HttpPost("orders/{invoiceId:guid}/returns")]
    [ProducesResponseType<CustomerReturnDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CreateReturnRequest(
        Guid invoiceId,
        [FromBody] CreateReturnRequestDto dto,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "return-create", 10, TimeSpan.FromMinutes(5));
        if (rateLimited != null) return rateLimited;
        if (returnService == null) return NotFound();

        var orderDetail = await customerAccountService.GetOrderDetailAsync(customer.Id, invoiceId, ct);
        if (orderDetail == null) return NotFound();

        var result = await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoiceId,
            OrderId = dto.OrderId,
            CustomerId = customer.Id,
            ReturnType = dto.ReturnType,
            CustomerNotes = dto.CustomerNotes,
            IsCustomerSelfService = true,
            AutoApprove = false,
            LineItems = (dto.LineItems ?? []).Select(li => new CreateReturnLineItemParameters
            {
                OriginalLineItemId = li.OriginalLineItemId,
                QuantityRequested = li.QuantityRequested,
                ReturnReasonId = li.ReturnReasonId,
                CustomerComments = li.CustomerComments
            }).ToList()
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to submit return request." });
        }

        var mapped = MapCustomerReturn(result.ResultObject);
        return CreatedAtAction(nameof(GetReturn), new { id = mapped.Id }, mapped);
    }

    [HttpPost("returns/{id:guid}/tracking")]
    [ProducesResponseType<CustomerReturnDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SubmitReturnTracking(
        Guid id,
        [FromBody] MarkReturnInTransitDto dto,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "return-tracking", 15, TimeSpan.FromMinutes(5));
        if (rateLimited != null) return rateLimited;
        if (returnService == null) return NotFound();

        var existing = await returnService.GetReturnAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var result = await returnService.MarkReturnInTransitAsync(new MarkReturnInTransitParameters
        {
            ReturnId = id,
            Carrier = dto.Carrier,
            TrackingNumber = dto.TrackingNumber,
            IsCustomerSelfService = true
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to update return tracking." });
        }

        return Ok(MapCustomerReturn(result.ResultObject));
    }

    [HttpPost("returns/{id:guid}/cancel")]
    [ProducesResponseType<CustomerReturnDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelReturn(
        Guid id,
        [FromBody] CancelReturnDto? dto = null,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return Unauthorized(new { error = "Sign in required." });
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "return-cancel", 10, TimeSpan.FromMinutes(5));
        if (rateLimited != null) return rateLimited;
        if (returnService == null) return NotFound();

        var existing = await returnService.GetReturnAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id) return NotFound();

        var result = await returnService.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = id,
            Reason = string.IsNullOrWhiteSpace(dto?.Reason) ? "Cancelled by customer" : dto.Reason,
            CancelledBy = customer.Email,
            IsCustomerSelfService = true
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(new { error = result.Messages.FirstOrDefault()?.Message ?? "Unable to cancel return." });
        }

        return Ok(MapCustomerReturn(result.ResultObject));
    }

    private CustomerReturnDto MapCustomerReturn(Return ret)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService?.GetCurrency(ret.CurrencyCode).Symbol ?? "$";
        return new CustomerReturnDto
        {
            Id = ret.Id,
            InvoiceId = ret.InvoiceId,
            InvoiceNumber = ret.Invoice?.InvoiceNumber ?? string.Empty,
            RmaNumber = ret.RmaNumber,
            Status = ret.Status,
            StatusLabel = ret.Status.GetStatusLabel(),
            StatusCssClass = ret.Status.GetStatusCssClass(),
            ReturnType = ret.ReturnType,
            ReturnTypeLabel = ret.ReturnType.GetReturnTypeLabel(),
            CustomerNotes = ret.CustomerNotes,
            RejectionReason = ret.RejectionReason,
            CancellationReason = ret.CancellationReason,
            Carrier = ret.Carrier,
            TrackingNumber = ret.TrackingNumber,
            RefundAmount = ret.RefundAmount,
            FormattedRefundAmount = FormatCustomerMoney(ret.RefundAmount, symbol),
            RestockingFee = ret.RestockingFee,
            CurrencyCode = ret.CurrencyCode,
            CurrencySymbol = symbol,
            CanSubmitTracking = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit,
            CanCancel = ret.Status is ReturnStatus.Requested or ReturnStatus.Pending or ReturnStatus.Approved,
            DateRequested = ret.DateRequested,
            DateApproved = ret.DateApproved,
            DateRejected = ret.DateRejected,
            DateInTransit = ret.DateInTransit,
            DateReceived = ret.DateReceived,
            DateCompleted = ret.DateCompleted,
            DateCancelled = ret.DateCancelled,
            LineItems = (ret.LineItems ?? []).Select(li => new CustomerReturnLineItemDto
            {
                Id = li.Id,
                OriginalLineItemId = li.OriginalLineItemId,
                Sku = li.Sku,
                Name = li.Name,
                QuantityRequested = li.QuantityRequested,
                QuantityReceived = li.QuantityReceived,
                UnitPrice = li.UnitPrice,
                FormattedUnitPrice = FormatCustomerMoney(li.UnitPrice, symbol),
                RefundAmount = li.RefundAmount,
                FormattedRefundAmount = FormatCustomerMoney(li.RefundAmount, symbol),
                ReturnReasonName = li.ReturnReason?.Name,
                CustomerComments = li.CustomerComments
            }).ToList()
        };
    }

    private string FormatCustomerMoney(decimal amount, string symbol) =>
        currencyService != null
            ? currencyService.FormatWithSymbol(amount, symbol)
            : $"{symbol}{amount:N2}";

    // =========================================================================
    // Customer Account Authentication Controls
    // =========================================================================

    [HttpPost("sign-out")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SignOut(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "sign-out", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        if (checkoutMemberService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Sign out is currently unavailable." });
        }

        await checkoutMemberService.SignOutAsync(ct);

        if (Response != null && HttpContext != null)
        {
            Response.Cookies.Delete(
                StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ConfirmationToken, storeContext),
                StorefrontCookieHelper.BuildDeleteOptions(
                    settings?.Value.Cookies,
                    HttpContext,
                    httpOnly: true,
                    defaultSameSite: SameSiteMode.Strict));
            Response.Cookies.Delete(
                StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext),
                StorefrontCookieHelper.BuildDeleteOptions(
                    settings?.Value.Cookies,
                    HttpContext,
                    httpOnly: true));
            HttpContext.Items.Remove("merchello:Basket");
        }

        return Ok(new { success = true });
    }

    [HttpPost("change-password")]
    [ProducesResponseType<ChangePasswordResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ChangePasswordResultDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequestDto dto, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(customer.Id, "change-password", 5, TimeSpan.FromMinutes(15));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        if (checkoutMemberService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Password change is currently unavailable." });
        }

        if (!customer.MemberKey.HasValue)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (string.IsNullOrWhiteSpace(dto.CurrentPassword) || string.IsNullOrWhiteSpace(dto.NewPassword))
        {
            return BadRequest(new ChangePasswordResultDto
            {
                Success = false,
                ErrorMessage = "Current password and new password are required."
            });
        }

        if (dto.ConfirmPassword != null && !string.Equals(dto.NewPassword, dto.ConfirmPassword, StringComparison.Ordinal))
        {
            return BadRequest(new ChangePasswordResultDto
            {
                Success = false,
                ErrorMessage = "New password and confirmation do not match."
            });
        }

        var result = await checkoutMemberService.ChangePasswordAsync(
            new ChangePasswordParameters
            {
                MemberKey = customer.MemberKey.Value,
                CurrentPassword = dto.CurrentPassword,
                NewPassword = dto.NewPassword
            },
            ct);

        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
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
            string.Equals(uri.Scheme, Request.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            Request.Host.HasValue &&
            string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            var expectedPort = Request.Host.Port ?? (IsHttpsRequest() ? 443 : 80);
            if (uri.Port == expectedPort)
            {
                return uri.ToString();
            }
        }

        return fallback;
    }

    private async Task<IActionResult?> ValidateCsrfProtectionAsync(CancellationToken ct)
    {
        var hasCustomCsrfHeader =
            !string.IsNullOrWhiteSpace(Request.Headers["X-Requested-With"].ToString()) ||
            !string.IsNullOrWhiteSpace(Request.Headers["X-Merchello-Csrf"].ToString());
        if (!hasCustomCsrfHeader)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cross-site request rejected." });
        }

        var originHeader = Request.Headers.Origin.ToString().Trim();
        if (!string.IsNullOrEmpty(originHeader))
        {
            if (string.Equals(originHeader, "null", StringComparison.OrdinalIgnoreCase) ||
                !await TryIsTrustedRequestOriginAsync(originHeader, ct))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cross-origin request rejected." });
            }
        }
        else
        {
            var refererHeader = Request.Headers.Referer.ToString().Trim();
            if (!string.IsNullOrEmpty(refererHeader) && !await TryIsTrustedRequestOriginAsync(refererHeader, ct))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cross-origin request rejected." });
            }
        }

        // A present Origin has already been verified as trusted above. Browsers always send Origin on
        // cross-site mutating requests, so a cross-site fetch without one cannot be attributed to a trusted origin.
        var secFetchSite = Request.Headers["Sec-Fetch-Site"].ToString().Trim();
        if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(originHeader))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cross-site request rejected." });
        }

        return null;
    }

    /// <summary>
    /// An Origin/Referer is trusted when it is the request's own host (ports equal, or both the default port of
    /// their scheme so TLS-terminating proxies work), the active store's Website URL origin, an origin the
    /// resolvable CORS policy allows with credentials, or (last resort) an already-written CORS response header.
    /// </summary>
    private async Task<bool> TryIsTrustedRequestOriginAsync(string originOrUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(originOrUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (IsSameHostAsRequest(uri) || await IsStoreWebsiteOriginAsync(uri, ct))
        {
            return true;
        }

        var normalizedOrigin = $"{uri.Scheme}://{uri.Authority}";
        return await IsAllowedByCorsPolicyWithCredentialsAsync(normalizedOrigin) ||
               IsCorsApprovedOrigin(normalizedOrigin);
    }

    private bool IsSameHostAsRequest(Uri uri)
    {
        if (!Request.Host.HasValue ||
            !string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestDefaultPort = IsHttpsRequest() ? 443 : 80;
        var requestPort = Request.Host.Port ?? requestDefaultPort;
        return uri.Port == requestPort || (uri.IsDefaultPort && requestPort == requestDefaultPort);
    }

    private async Task<bool> IsStoreWebsiteOriginAsync(Uri uri, CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return false;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
        return !string.IsNullOrWhiteSpace(websiteUrl) &&
               Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var websiteUri) &&
               (websiteUri.Scheme == Uri.UriSchemeHttps || websiteUri.Scheme == Uri.UriSchemeHttp) &&
               string.Equals(uri.Scheme, websiteUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, websiteUri.Host, StringComparison.OrdinalIgnoreCase) &&
               uri.Port == websiteUri.Port;
    }

    /// <summary>
    /// Resolves the CORS policy the way CorsMiddleware does (endpoint metadata first, then the default policy)
    /// because the middleware only writes Access-Control-Allow-Origin when the response starts.
    /// </summary>
    private async Task<bool> IsAllowedByCorsPolicyWithCredentialsAsync(string origin)
    {
        if (corsPolicyProvider == null)
        {
            return false;
        }

        var corsMetadata = HttpContext.GetEndpoint()?.Metadata.GetMetadata<ICorsMetadata>();
        if (corsMetadata is IDisableCorsAttribute)
        {
            return false;
        }

        var policy = (corsMetadata as ICorsPolicyMetadata)?.Policy ??
                     await corsPolicyProvider.GetPolicyAsync(HttpContext, (corsMetadata as IEnableCorsAttribute)?.PolicyName);

        return policy is { AllowAnyOrigin: false, SupportsCredentials: true } &&
               policy.IsOriginAllowed(origin);
    }

    private bool IsCorsApprovedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        var allowedOrigin = Response.Headers.AccessControlAllowOrigin.ToString().Trim();
        return !string.IsNullOrEmpty(allowedOrigin) &&
               !string.Equals(allowedOrigin, "*", StringComparison.Ordinal) &&
               string.Equals(allowedOrigin, origin.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private bool IsHttpsRequest()
        => Request.IsHttps || string.Equals(Request.Scheme, "https", StringComparison.OrdinalIgnoreCase);

    private IActionResult? CheckMutationRateLimit(Guid customerId, string action, int maxAttempts, TimeSpan window)
    {
        if (rateLimiter == null)
        {
            return null;
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var ipLimit = rateLimiter.TryAcquire($"account-mutation-ip:{clientIp}", 60, TimeSpan.FromMinutes(1));
        if (!ipLimit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again later." });
        }

        var customerLimit = rateLimiter.TryAcquire($"account:{action}:{customerId}", maxAttempts, window);
        if (!customerLimit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again later." });
        }

        return null;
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
