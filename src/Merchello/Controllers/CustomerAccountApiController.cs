using System.Globalization;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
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
using Merchello.Core.Locality.Extensions;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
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
    ICurrencyService? currencyService = null,
    ILogger<CustomerAccountApiController>? logger = null,
    ICheckoutService? checkoutService = null,
    ICheckoutSessionService? checkoutSessionService = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : ControllerBase
{
    [HttpGet("profile")]
    [ProducesResponseType<CustomerProfileDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProfile(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null)
        {
            return await NoCustomerAsync();
        }

        var profile = await customerAccountService.GetProfileAsync(customer.Id, ct);
        return profile == null ? NotFound() : Ok(await WithConfirmationOfferAsync(profile));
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
            return await NoCustomerAsync();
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

        return Ok(await WithConfirmationOfferAsync(result.ResultObject));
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
            return await NoCustomerAsync();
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
        return profile == null ? NotFound() : Ok(await WithConfirmationOfferAsync(profile));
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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

        Core.Accounting.Models.RenderedDocumentResult? rendered;
        try
        {
            rendered = await orderDocumentRenderer.RenderInvoicePdfAsync(invoiceId, templateAlias: null, ct);
            if (rendered != null && !string.Equals(rendered.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
            {
                // Fall back to forced PDF rendering when the merchant's default invoice template is configured for HTML output.
                rendered = await orderDocumentRenderer.RenderBatchPrintAsync(
                    new RenderOrderDocumentParameters
                    {
                        InvoiceIds = [invoiceId],
                        TemplateAlias = DocumentTemplateService.InvoicePdfAlias,
                        ForcePdf = true
                    },
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogError(ex, "Failed to generate invoice PDF for invoice {InvoiceId}.", invoiceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Unable to generate invoice PDF." });
        }

        if (rendered == null)
        {
            return NotFound();
        }

        if (!string.Equals(rendered.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            logger?.LogWarning(
                "Rejected non-PDF output ({ContentType}) from invoice PDF renderer for invoice {InvoiceId}.",
                rendered.ContentType,
                invoiceId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Unable to generate invoice PDF." });
        }

        if (Response != null)
        {
            Response.Headers["Cache-Control"] = "private, no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
        }

        return File(rendered.Content, "application/pdf", rendered.FileName);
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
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
            return await NoCustomerAsync();
        }

        // Anybody can register somebody else's address. Cards that were sent to an address are only shown to a member
        // who proved that it is theirs. Cards that were issued to the customer are always shown.
        var member = await memberManager.GetCurrentMemberAsync();
        var provenEmail = member.HasConfirmed(customer.Email, HttpContext?.User) ? customer.Email : string.Empty;
        var cards = await customerAccountService.GetGiftCardsAsync(customer.Id, provenEmail, ct);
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
            return await NoCustomerAsync();
        }

        if (digitalProductService == null)
        {
            return Ok(new List<DownloadLinkDto>());
        }

        var links = await digitalProductService.GetCustomerDownloadsAsync(new GetCustomerDownloadsParameters
        {
            CustomerId = customer.Id
        }, ct);

        var hiddenInvoiceIds = await GetHiddenInvoiceIdsAsync(customer.Id, ct);
        var now = DateTime.UtcNow;
        var dtos = links.Where(l => !hiddenInvoiceIds.Contains(l.InvoiceId)).Select(l => new DownloadLinkDto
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
            return await NoCustomerAsync();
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
        if (customer == null) return await NoCustomerAsync();
        if (subscriptionService == null) return Ok(new List<SubscriptionListItemDto>());

        var subs = await subscriptionService.GetByCustomerAsync(customer.Id, ct);
        var hiddenIds = await GetHiddenSubscriptionIdsAsync(customer.Id, ct);
        return Ok(subs.Where(s => !hiddenIds.Contains(s.Id)).ToList());
    }

    [HttpGet("subscriptions/{id:guid}")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubscription(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPost("subscriptions/{id:guid}/cancel")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelSubscription(Guid id, [FromBody] CancelSubscriptionDto? dto = null, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-cancel", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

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
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-pause", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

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
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-resume", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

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
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-portal", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

        var defaultReturnUrl = $"{Request.Scheme}://{Request.Host}/account";
        var returnUrl = ResolveSafeSameOriginReturnUrl(dto?.ReturnUrl, defaultReturnUrl);
        var res = await subscriptionService.CreateCustomerPortalUrlAsync(id, returnUrl, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to open billing portal." });
        return Ok(new { url = res.ResultObject });
    }

    [HttpPut("subscriptions/{id:guid}/shipping-address")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<SubscriptionRenewalPriceChangeDto>(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSubscriptionShippingAddress(
        Guid id,
        [FromBody] UpdateSubscriptionShippingAddressDto dto,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-ship-addr", 15, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();
        if (dto?.ShippingAddress == null) return BadRequest(new { error = "Shipping address is required." });

        var res = await subscriptionService.UpdateShippingAddressAsync(
            new UpdateSubscriptionShippingAddressParameters
            {
                SubscriptionId = id,
                ShippingAddress = dto.ShippingAddress.ToAddress(),
                ConfirmedRenewalTotal = dto.ConfirmedRenewalTotal
            },
            ct);
        if (res.RequiredConfirmation != null) return Conflict(res.RequiredConfirmation);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to update shipping address." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPost("subscriptions/{id:guid}/skip")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SkipNextDelivery(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-skip", 10, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

        var res = await subscriptionService.SkipNextDeliveryAsync(id, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to skip next delivery." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPut("subscriptions/{id:guid}/quantity")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<SubscriptionRenewalPriceChangeDto>(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSubscriptionQuantity(
        Guid id,
        [FromBody] UpdateSubscriptionQuantityDto dto,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-qty", 15, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

        var res = await subscriptionService.UpdateQuantityAsync(
            new UpdateSubscriptionQuantityParameters
            {
                SubscriptionId = id,
                Quantity = dto.Quantity,
                ConfirmedRenewalTotal = dto.ConfirmedRenewalTotal
            },
            ct);
        if (res.RequiredConfirmation != null) return Conflict(res.RequiredConfirmation);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to update subscription quantity." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    [HttpPut("subscriptions/{id:guid}/payment-method")]
    [ProducesResponseType<SubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSubscriptionPaymentMethod(
        Guid id,
        [FromBody] UpdateSubscriptionPaymentMethodDto dto,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "sub-pm", 15, TimeSpan.FromMinutes(1));
        if (rateLimited != null) return rateLimited;
        if (subscriptionService == null) return NotFound();

        if (!await IsOwnSubscriptionAsync(customer.Id, id, ct)) return NotFound();

        var res = await subscriptionService.UpdatePaymentMethodAsync(id, dto.SavedPaymentMethodId, ct);
        if (!res.Success) return BadRequest(new { error = res.Messages.FirstOrDefault()?.Message ?? "Unable to update subscription payment method." });
        return Ok(await subscriptionService.GetDetailByIdAsync(id, ct));
    }

    // =========================================================================
    // Customer Self-Service Returns / RMA (Phase 5)
    // =========================================================================

    [HttpGet("returns")]
    [ProducesResponseType<List<CustomerReturnDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetReturns(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (returnService == null) return Ok(new List<CustomerReturnDto>());

        var paged = await returnService.QueryReturnsAsync(new ReturnQueryParameters
        {
            CustomerId = customer.Id,
            ExcludedInvoiceIds = await GetHiddenInvoiceIdsAsync(customer.Id, ct),
            Page = Math.Max(1, page),
            PageSize = Math.Clamp(pageSize, 1, 100)
        }, ct);

        if (Response != null)
        {
            Response.Headers["X-Total-Count"] = paged.TotalItems.ToString(CultureInfo.InvariantCulture);
            Response.Headers["X-Has-More"] = paged.HasNextPage ? "true" : "false";
        }

        var returnAddress = await ResolveStoreReturnAddressAsync(ct);
        return Ok(paged.Items.Select(r => MapCustomerReturn(r, returnAddress)).ToList());
    }

    [HttpGet("returns/{id:guid}")]
    [ProducesResponseType<CustomerReturnDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturn(Guid id, CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
        if (returnService == null) return NotFound();

        var ret = await returnService.GetReturnAsync(id, ct);
        if (ret == null || ret.CustomerId != customer.Id || await IsHiddenAsync(customer.Id, ret.InvoiceId, ct)) return NotFound();

        var returnAddress = await ResolveStoreReturnAddressAsync(ct);
        return Ok(MapCustomerReturn(ret, returnAddress));
    }

    [HttpGet("return-reasons")]
    [ProducesResponseType<List<ReturnReasonDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetReturnReasons(CancellationToken ct = default)
    {
        var customer = await GetCurrentCustomerAsync(ct);
        if (customer == null) return await NoCustomerAsync();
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
        if (customer == null) return await NoCustomerAsync();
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
                FormattedEffectiveRefundableUnitAmount = FormatCustomerMoney(li.EffectiveRefundableUnitAmount, symbol, eligibility.CurrencyCode),
                NetLineTotal = li.NetLineTotal,
                AlreadyReturnedRefundAmount = li.AlreadyReturnedRefundAmount,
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
        if (customer == null) return await NoCustomerAsync();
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

        var returnAddress = await ResolveStoreReturnAddressAsync(ct);
        var mapped = MapCustomerReturn(result.ResultObject, returnAddress);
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
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "return-tracking", 15, TimeSpan.FromMinutes(5));
        if (rateLimited != null) return rateLimited;
        if (returnService == null) return NotFound();

        var existing = await returnService.GetReturnAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id || await IsHiddenAsync(customer.Id, existing.InvoiceId, ct)) return NotFound();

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

        var returnAddress = await ResolveStoreReturnAddressAsync(ct);
        return Ok(MapCustomerReturn(result.ResultObject, returnAddress));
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
        if (customer == null) return await NoCustomerAsync();
        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError) return csrfError;
        var rateLimited = CheckMutationRateLimit(customer.Id, "return-cancel", 10, TimeSpan.FromMinutes(5));
        if (rateLimited != null) return rateLimited;
        if (returnService == null) return NotFound();

        var existing = await returnService.GetReturnAsync(id, ct);
        if (existing == null || existing.CustomerId != customer.Id || await IsHiddenAsync(customer.Id, existing.InvoiceId, ct)) return NotFound();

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

        var returnAddress = await ResolveStoreReturnAddressAsync(ct);
        return Ok(MapCustomerReturn(result.ResultObject, returnAddress));
    }

    private async Task<string?> ResolveStoreReturnAddressAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Returns?.ReturnAddressOverride))
            {
                return runtime.Returns.ReturnAddressOverride.Trim();
            }

            if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store?.Address))
            {
                return runtime.Merchello.Store.Address.Trim();
            }
        }

        var fallback = settings?.Value.Store?.Address;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
    }

    private CustomerReturnDto MapCustomerReturn(Return ret, string? returnAddress = null)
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
            FormattedRefundAmount = FormatCustomerMoney(ret.RefundAmount, symbol, ret.CurrencyCode),
            RestockingFee = ret.RestockingFee,
            FormattedRestockingFee = FormatCustomerMoney(ret.RestockingFee, symbol, ret.CurrencyCode),
            ReturnAddress = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit ? returnAddress : null,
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
                FormattedUnitPrice = FormatCustomerMoney(li.UnitPrice, symbol, ret.CurrencyCode),
                RefundAmount = li.RefundAmount,
                FormattedRefundAmount = FormatCustomerMoney(li.RefundAmount, symbol, ret.CurrencyCode),
                ReturnReasonName = li.ReturnReason?.Name,
                CustomerComments = li.CustomerComments
            }).ToList()
        };
    }

    private string FormatCustomerMoney(decimal amount, string symbol, string? currencyCode = null)
    {
        if (currencyService == null)
        {
            return $"{symbol}{amount:N2}";
        }

        var decimals = !string.IsNullOrWhiteSpace(currencyCode)
            ? currencyService.GetDecimalPlaces(currencyCode)
            : 2;
        return currencyService.FormatWithSymbol(amount, symbol, decimals);
    }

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
        // Allow any authenticated Umbraco member to sign out even if their Customer record is missing or anonymized,
        // so the member authentication cookie is always cleared cleanly.
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(member.Key, "sign-out", 20, TimeSpan.FromMinutes(1));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        if (checkoutMemberService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Sign out is currently unavailable." });
        }

        if (checkoutService != null && checkoutSessionService != null)
        {
            var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
            if (currentBasket != null)
            {
                var session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, ct);
                var (prunedCards, prunedChanged) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(session.AppliedGiftCards, currentCustomerId: null);
                if (prunedChanged)
                {
                    await checkoutSessionService.SaveAppliedGiftCardsAsync(currentBasket.Id, prunedCards, ct);
                }
            }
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
            SetAsideBasketCookie.Delete(HttpContext, settings?.Value.Cookies, storeContext);
            Response.Cookies.Delete(
                StorefrontCookieHelper.ResolveCookieName(QuotedBasket.OwnCartCookie, storeContext),
                StorefrontCookieHelper.BuildDeleteOptions(
                    settings?.Value.Cookies,
                    HttpContext,
                    httpOnly: true));
            HttpContext.Items.Remove("merchello:Basket");
        }

        return Ok(new { success = true });
    }

    /// <summary>
    /// Emails the signed-in member a link that proves their address. It is the password reset link: only somebody who can
    /// read the mail can choose the new password, which also locks out whoever registered the address before.
    /// </summary>
    [HttpPost("confirm-email")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ConfirmEmail(CancellationToken ct = default)
    {
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Unauthorized(new { error = "Sign in required." });
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
        }

        var rateLimited = CheckMutationRateLimit(member.Key, "confirm-email", 3, TimeSpan.FromHours(1));
        if (rateLimited != null)
        {
            return rateLimited;
        }

        if (checkoutMemberService == null || string.IsNullOrWhiteSpace(member.Email))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This is currently unavailable." });
        }

        // A shop can also send this email in its own way, with a webhook for example. Merchello then cannot say that it was sent.
        await checkoutMemberService.InitiatePasswordResetAsync(member.Email, ct: ct);
        return Ok(new { success = true, isEmailSent = await checkoutMemberService.SendsPasswordResetEmailsAsync(ct) });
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
            return await NoCustomerAsync();
        }

        if (await ValidateCsrfProtectionAsync(ct) is { } csrfError)
        {
            return csrfError;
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

        var rateLimited = CheckMutationRateLimit(customer.Id, "change-password", 5, TimeSpan.FromMinutes(15));
        if (rateLimited != null)
        {
            return rateLimited;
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

    private Task<IActionResult?> ValidateCsrfProtectionAsync(CancellationToken ct)
        => StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, ct);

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

    /// <summary>
    /// Orders that only match the account by an email address its holder has not confirmed. They answer as "not found".
    /// </summary>
    private async Task<IReadOnlyCollection<Guid>> GetHiddenInvoiceIdsAsync(Guid customerId, CancellationToken ct) =>
        orderVisibilityService == null ? [] : (await orderVisibilityService.GetHiddenInvoiceIdsAsync(customerId, ct)).ToList();

    private async Task<bool> IsHiddenAsync(Guid customerId, Guid invoiceId, CancellationToken ct) =>
        (await GetHiddenInvoiceIdsAsync(customerId, ct)).Contains(invoiceId);

    private async Task<CustomerProfileDto> WithConfirmationOfferAsync(CustomerProfileDto profile)
    {
        profile.CanConfirmEmail = EmailAddressMatch.IsSame((await memberManager.GetCurrentMemberAsync())?.Email, profile.Email);
        return profile;
    }

    /// <summary>
    /// Subscriptions that began with such an order. Every action on a subscription checks this too.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> GetHiddenSubscriptionIdsAsync(Guid customerId, CancellationToken ct) =>
        orderVisibilityService == null ? new HashSet<Guid>() : await orderVisibilityService.GetHiddenSubscriptionIdsAsync(customerId, ct);

    private async Task<bool> IsOwnSubscriptionAsync(Guid customerId, Guid subscriptionId, CancellationToken ct) =>
        subscriptionService != null &&
        await subscriptionService.GetByIdAsync(subscriptionId, ct) is { } subscription &&
        subscription.CustomerId == customerId &&
        !(await GetHiddenSubscriptionIdsAsync(customerId, ct)).Contains(subscriptionId);

    /// <summary>
    /// A member who has not ordered yet has no customer record. Signing in again would not help them, so they get another
    /// answer than somebody who is not signed in.
    /// </summary>
    private async Task<IActionResult> NoCustomerAsync() =>
        await memberManager.GetCurrentMemberAsync() == null
            ? Unauthorized(new { error = "Sign in required." })
            : NotFound(new { error = "This account has no orders or details yet.", code = "no_customer" });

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
