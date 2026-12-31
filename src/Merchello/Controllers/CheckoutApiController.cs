using Merchello.Core;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Parameters;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Helpers;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Extensions;
using Merchello.Filters;
using Merchello.Routing;
using Merchello.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// API controller for checkout operations.
/// </summary>
[ApiController]
[Route("api/merchello/checkout")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
[ServiceFilter(typeof(CheckoutExceptionFilter))]
[AgentCheckoutContext]
public class CheckoutApiController(
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    ICheckoutValidator checkoutValidator,
    ICheckoutMemberService checkoutMemberService,
    ICheckoutDiscountService checkoutDiscountService,
    IAddressLookupService addressLookupService,
    IRateLimiter rateLimiter,
    IStorefrontContextService storefrontContext,
    ICheckoutDtoMapper checkoutDtoMapper,
    ICurrencyConversionService currencyConversion,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<CheckoutApiController> logger,
    IAbandonedCheckoutService? abandonedCheckoutService = null,
    ICustomerService? customerService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStatementService? statementService = null,
    IMemberManager? memberManager = null,
    ICheckoutStateService? checkoutStateService = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IInvoiceService? invoiceService = null,
    IUpsellEngine? upsellEngine = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    ICustomerAddressService? customerAddressService = null,
    ICheckoutPaymentGuardService? guardService = null,
    IStoreContext? storeContext = null,
    IPendingDiscountCodeService? pendingDiscountCodeService = null,
    IGiftCardService? giftCardService = null,
    IDiscountService? discountService = null,
    IOrderStatusLookupService? orderStatusLookupService = null,
    ICorsPolicyProvider? corsPolicyProvider = null,
    ICustomerOrderVisibilityService? orderVisibilityService = null) : ControllerBase
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private string BasketCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext);
    private string ConfirmationTokenCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ConfirmationToken, storeContext);

    private string? PeekPendingDiscountCode(CheckoutBasketDto? basketDto = null)
    {
        var pending = pendingDiscountCodeService?.GetPendingCode();
        if (string.IsNullOrWhiteSpace(pending))
        {
            return null;
        }

        if (basketDto?.AppliedDiscounts != null &&
            basketDto.AppliedDiscounts.Any(d => string.Equals(d.Code, pending, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return pending;
    }

    private CheckoutBasketDto? AttachPendingDiscountCode(CheckoutBasketDto? basketDto)
    {
        if (basketDto != null)
        {
            basketDto.PendingDiscountCode = PeekPendingDiscountCode(basketDto);
        }

        return basketDto;
    }

    private const int MaxRecoveryAttemptsPerMinute = 10;
    private const int MaxCaptureAttemptsPerMinute = 30;
    private static readonly TimeSpan RecoveryRateLimitWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The notice about the obsolete GET is logged once, until the site restarts.
    /// </summary>
    private static readonly TimeSpan RecoveryGetNoticeInterval = TimeSpan.FromDays(3650);

    private const int MaxCheckEmailAttemptsPerMinute = 10;
    private static readonly TimeSpan CheckEmailRateLimitWindow = TimeSpan.FromMinutes(1);
    private const int MaxAddressLookupSuggestionsPerMinute = 30;
    private const int MaxAddressLookupResolvesPerMinute = 20;
    private const int MaxResetTokenAttemptsPerMinute = 10;
    private const int MaxCheckoutFlowRequestsPerMinute = 60;
    private static readonly TimeSpan AddressLookupRateLimitWindow = TimeSpan.FromMinutes(1);
    private static readonly HashSet<string> DisallowedTermsViewNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Singlepage",
        "Confirmation",
        "Postpurchase",
        "Return",
        "Cancel",
        "Resetpassword",
        "Recoverystatus",
        "Recoveryunsubscribe",
        "Layout",
        "Ordersummary",
        "Orderlookup",
        "Orderstatus",
        "Addressform",
        "Expresscheckout",
        "Viewimports"
    };

    /// <summary>
    /// Get the canonical, versioned checkout state snapshot (basket, shipping groups, addresses,
    /// payment methods, saved methods, express config, address lookup, and checkout upsells).
    /// </summary>
    [HttpGet("state")]
    [ProducesResponseType<CheckoutStateDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCheckoutState(
        [FromQuery] string? countryCode = null,
        [FromQuery] string? regionCode = null,
        [FromQuery] string? postalCode = null,
        [FromQuery] bool includePaymentOptions = true,
        [FromQuery] bool includeUpsells = true,
        CancellationToken ct = default)
    {
        if (checkoutStateService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Checkout state service is unavailable." });
        }

        var state = await checkoutStateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            CountryCode = countryCode,
            RegionCode = regionCode,
            PostalCode = postalCode,
            IncludePaymentOptions = includePaymentOptions,
            IncludeUpsells = includeUpsells
        }, ct);

        var pendingStateCode = PeekPendingDiscountCode(state.Basket);
        state.PendingDiscountCode = pendingStateCode;
        if (state.Basket != null)
        {
            state.Basket.PendingDiscountCode = pendingStateCode;
        }

        return Ok(state);
    }

    /// <summary>
    /// Persistent HMAC-signed guest order status API endpoint for headless storefronts.
    /// Does not require the 24-hour confirmation cookie or a logged-in member session.
    /// </summary>
    [HttpGet("order-status/{token}")]
    [ProducesResponseType<OrderStatusViewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetGuestOrderStatus(string token, CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        if (orderStatusLookupService == null)
        {
            return NotFound();
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var limit = rateLimiter.TryAcquire($"order-status:{clientIp}", 60, TimeSpan.FromMinutes(1));
        if (!limit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please wait a minute and try again." });
        }

        var status = await orderStatusLookupService.GetOrderStatusByTokenAsync(token, cancellationToken: ct);
        if (status == null)
        {
            return NotFound();
        }

        return Ok(status);
    }

    /// <summary>
    /// Rate-limited Guest Order Lookup API endpoint (Order # + Email) for headless storefronts.
    /// Returns identical responses for unknown orders and mismatched emails (no existence oracle).
    /// </summary>
    [HttpPost("order-lookup")]
    [ProducesResponseType<OrderLookupResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<OrderLookupResponseDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<OrderLookupResponseDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> LookupGuestOrder([FromBody] OrderLookupRequestDto request, CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        var trimmedOrder = (request.OrderNumber ?? string.Empty).Trim();
        var trimmedEmail = (request.Email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedOrder) || string.IsNullOrWhiteSpace(trimmedEmail))
        {
            return BadRequest(new OrderLookupResponseDto
            {
                Found = false,
                Message = "Order number and email address are required."
            });
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var normalizedOrderKey = trimmedOrder.TrimStart('#').Trim().ToUpperInvariant();
        var ipLimit = rateLimiter.TryAcquire($"order-lookup-ip:{clientIp}", 15, TimeSpan.FromMinutes(15));
        var orderLimit = rateLimiter.TryAcquire($"order-lookup:{clientIp}:{normalizedOrderKey}", 5, TimeSpan.FromMinutes(15));
        if (!ipLimit.IsAllowed || !orderLimit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new OrderLookupResponseDto
            {
                Found = false,
                Message = "Too many lookup attempts. Please wait a few minutes and try again."
            });
        }

        if (orderStatusLookupService == null)
        {
            return Ok(new OrderLookupResponseDto
            {
                Found = false,
                Message = "We couldn't find an order matching that order number and email address."
            });
        }

        var (order, _, statusUrl) = await orderStatusLookupService.LookupOrderAsync(
            trimmedOrder,
            trimmedEmail,
            cancellationToken: ct);

        if (order == null)
        {
            return Ok(new OrderLookupResponseDto
            {
                Found = false,
                Message = "We couldn't find an order matching that order number and email address."
            });
        }

        return Ok(new OrderLookupResponseDto
        {
            Found = true,
            OrderStatusUrl = statusUrl,
            Order = order
        });
    }

    /// <summary>
    /// Get order confirmation details for a completed invoice (headless / SPA receipt endpoint).
    /// Requires a valid Merchello.ConfirmationToken cookie bound to <paramref name="invoiceId"/>
    /// or an authenticated Umbraco member who owns the invoice.
    /// </summary>
    [HttpGet("confirmation/{invoiceId:guid}")]
    [ProducesResponseType<OrderConfirmationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderConfirmation(Guid invoiceId, CancellationToken ct = default)
    {
        // Prevent browser/proxy caching of order receipt data (matches built-in /checkout/confirmation)
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";

        var confirmationToken = Request.Cookies[ConfirmationTokenCookieName];
        var hasValidToken = dataProtectionProvider != null &&
            ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, confirmationToken, invoiceId);

        var rawCurrentMember = memberManager != null
            ? await memberManager.GetCurrentMemberAsync()
            : null;

        if (!hasValidToken && rawCurrentMember == null)
        {
            logger.LogWarning(
                "Unauthorized confirmation API access attempt for invoice {InvoiceId}. TokenState={TokenState}",
                invoiceId,
                string.IsNullOrWhiteSpace(confirmationToken) ? "missing" : "invalid");
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
        }

        var invoice = invoiceService != null
            ? await invoiceService.GetInvoiceAsync(invoiceId, ct)
            : null;

        if (invoice != null && (guardService != null ? !guardService.IsInvoiceInActiveStore(invoice) : invoice.StoreId.HasValue))
        {
            logger.LogWarning(
                "Cross-store confirmation API access blocked for invoice {InvoiceId}.",
                invoiceId);
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
        }

        var isGuestOnlyConfirmation = await IsGuestOnlyCheckoutAsync(invoice: invoice, ct: ct);
        var currentMember = isGuestOnlyConfirmation ? null : rawCurrentMember;

        if (!hasValidToken && currentMember == null)
        {
            logger.LogWarning(
                "Unauthorized confirmation API access attempt for invoice {InvoiceId} under GuestOnly policy without confirmation token.",
                invoiceId);
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
        }

        if (currentMember != null)
        {
            if (invoice == null)
            {
                if (hasValidToken)
                {
                    return NotFound(new { message = "Order confirmation not found." });
                }

                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
            }

            if (invoice.CustomerId != Guid.Empty)
            {
                var customer = customerService != null
                    ? await customerService.GetByMemberKeyAsync(currentMember.Key, ct)
                    : null;

                var isUnlinkedMemberViewingGuestOrderWithValidToken = false;
                if (customer == null && hasValidToken && customerService != null)
                {
                    var invoiceCustomer = await customerService.GetByIdAsync(invoice.CustomerId, ct);
                    isUnlinkedMemberViewingGuestOrderWithValidToken = invoiceCustomer is { MemberKey: null };
                }

                if (!isUnlinkedMemberViewingGuestOrderWithValidToken &&
                    (customer == null || customer.Id != invoice.CustomerId))
                {
                    logger.LogWarning(
                        "Authenticated member {MemberKey} attempted to access confirmation API for invoice {InvoiceId} owned by another customer",
                        currentMember.Key,
                        invoiceId);
                    return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
                }

                // The browser that placed the order has the token. An account that only has the same address does not see it.
                if (!hasValidToken && orderVisibilityService != null && await orderVisibilityService.IsHiddenAsync(invoice, ct))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
                }
            }
            else if (!hasValidToken)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have permission to view this order confirmation." });
            }
        }

        var confirmation = await checkoutService.GetOrderConfirmationAsync(invoiceId, ct);
        if (confirmation == null)
        {
            return NotFound(new { message = "Order confirmation not found." });
        }

        var effectiveStoreCurrencyCode = _settings.StoreCurrencyCode;
        if (_storeSettingsService != null)
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            effectiveStoreCurrencyCode = runtime.Merchello.StoreCurrencyCode;
        }

        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        checkoutDtoMapper.EnrichOrderConfirmationDisplay(confirmation, displayContext, effectiveStoreCurrencyCode);
        await checkoutDtoMapper.PopulateLineItemImagesAsync(confirmation.LineItems, ct);

        if (!confirmation.IsCancelled && !confirmation.IsRefunded && upsellEngine != null)
        {
            try
            {
                var rawSuggestions = await upsellEngine.GetSuggestionsForInvoiceLocationAsync(
                    confirmation.InvoiceId,
                    UpsellDisplayLocation.Confirmation,
                    ct);

                confirmation.ConfirmationUpsells = rawSuggestions
                    .Where(s => s.Products.Count > 0 || !string.IsNullOrWhiteSpace(s.Message))
                    .Select(s => MapConfirmationUpsellSuggestionToDto(s))
                    .ToList();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load confirmation upsells for invoice {InvoiceId}", confirmation.InvoiceId);
            }
        }

        // Defensively clear the basket cookie only if it still references the completed invoice's basket
        if (invoice?.BasketId is Guid completedBasketId &&
            Request.Cookies.TryGetValue(BasketCookieName, out var basketCookie) &&
            Guid.TryParse(basketCookie, out var cookieBasketId) &&
            cookieBasketId == completedBasketId)
        {
            Response.Cookies.Delete(
                BasketCookieName,
                StorefrontCookieHelper.BuildDeleteOptions(
                    _settings.Cookies,
                    HttpContext,
                    httpOnly: true));
            HttpContext.Items.Remove("merchello:Basket");
        }

        return Ok(confirmation);
    }

    private UpsellSuggestionDto MapConfirmationUpsellSuggestionToDto(UpsellSuggestion suggestion) => new()
    {
        UpsellRuleId = suggestion.UpsellRuleId,
        Heading = suggestion.Heading,
        Message = suggestion.Message,
        CheckoutMode = suggestion.CheckoutMode,
        DefaultChecked = suggestion.DefaultChecked,
        DisplayStyles = suggestion.DisplayStyles,
        Products = suggestion.Products.Select(p => new UpsellProductDto
        {
            ProductId = p.ProductId,
            ProductRootId = p.ProductRootId,
            Name = p.Name,
            Description = p.Description,
            Sku = p.Sku,
            Price = p.Price,
            FormattedPrice = p.FormattedPrice,
            PriceIncludesTax = p.PriceIncludesTax,
            TaxRate = p.TaxRate,
            TaxAmount = p.TaxAmount,
            FormattedTaxAmount = p.FormattedTaxAmount,
            OnSale = p.OnSale,
            PreviousPrice = p.PreviousPrice,
            FormattedPreviousPrice = p.FormattedPreviousPrice,
            Url = p.Url,
            ImageUrl = ResolveFirstConfirmationImageUrl(p.Images),
            ProductTypeName = p.ProductTypeName,
            AvailableForPurchase = p.AvailableForPurchase,
            HasVariants = p.HasVariants,
            Variants = p.Variants?.Select(v => new UpsellVariantDto
            {
                ProductId = v.ProductId,
                Name = v.Name,
                Sku = v.Sku,
                Price = v.Price,
                FormattedPrice = v.FormattedPrice,
                AvailableForPurchase = v.AvailableForPurchase
            }).ToList()
        }).ToList()
    };

    private string? ResolveFirstConfirmationImageUrl(List<string> images)
    {
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image))
            {
                continue;
            }

            if (image.StartsWith('/') ||
                image.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                image.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return image;
            }

            var resolved = mediaUrlResolver?.ResolveMediaUrl(image);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    /// <summary>
    /// Get the current basket with formatted totals.
    /// </summary>
    [HttpGet("basket")]
    public async Task<IActionResult> GetBasket(CancellationToken ct)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var currencyContext = await storefrontContext.GetCurrencyContextAsync(ct);

        if (basket == null || basket.LineItems.Count == 0)
        {
            string storeCurrencySymbol;
            if (!string.IsNullOrWhiteSpace(currencyContext.StoreCurrencyCode))
            {
                storeCurrencySymbol = currencyService.GetCurrency(currencyContext.StoreCurrencyCode).Symbol;
            }
            else if (_storeSettingsService != null)
            {
                var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
                storeCurrencySymbol = runtime.Merchello.CurrencySymbol;
            }
            else
            {
                storeCurrencySymbol = _settings.CurrencySymbol;
            }
            return Ok(new CheckoutBasketDto
            {
                IsEmpty = true,
                CurrencySymbol = storeCurrencySymbol,
                DisplayCurrencyCode = currencyContext.CurrencyCode,
                DisplayCurrencySymbol = currencyContext.CurrencySymbol,
                ExchangeRate = currencyContext.ExchangeRate,
                PendingDiscountCode = PeekPendingDiscountCode()
            });
        }

        return Ok(AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(basket, ct)));
    }

    /// <summary>
    /// Get available countries for shipping (based on warehouse service regions).
    /// </summary>
    [HttpGet("shipping/countries")]
    public async Task<IActionResult> GetShippingCountries(CancellationToken ct)
    {
        var countries = await checkoutService.GetAvailableCountriesAsync(
            new GetAvailableShippingCountriesParameters(),
            ct);
        var dtos = countries.Select(c => new CountryDto { Code = c.Code, Name = c.Name }).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Get available regions for shipping in a country (based on warehouse service regions).
    /// </summary>
    [HttpGet("shipping/regions/{countryCode}")]
    public async Task<IActionResult> GetShippingRegions(string countryCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return BadRequest("Country code is required.");
        }

        var regions = await checkoutService.GetAvailableRegionsAsync(
            new GetAvailableShippingRegionsParameters { CountryCode = countryCode },
            ct);
        var normalizedCountryCode = countryCode.Trim().ToUpperInvariant();
        var dtos = regions.Select(r => new RegionDto { CountryCode = normalizedCountryCode, RegionCode = r.RegionCode, Name = r.Name }).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Get all countries for billing (no restrictions).
    /// </summary>
    [HttpGet("billing/countries")]
    public async Task<IActionResult> GetBillingCountries(CancellationToken ct)
    {
        var countries = await checkoutService.GetAllCountriesAsync(
            new GetAvailableBillingCountriesParameters(),
            ct);
        var dtos = countries.Select(c => new CountryDto { Code = c.Code, Name = c.Name }).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Get all regions for billing in a country (no restrictions).
    /// </summary>
    [HttpGet("billing/regions/{countryCode}")]
    public async Task<IActionResult> GetBillingRegions(string countryCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return BadRequest("Country code is required.");
        }

        var regions = await checkoutService.GetAllRegionsAsync(
            new GetAvailableBillingRegionsParameters { CountryCode = countryCode },
            ct);
        var normalizedCountryCode = countryCode.Trim().ToUpperInvariant();
        var dtos = regions.Select(r => new RegionDto { CountryCode = normalizedCountryCode, RegionCode = r.RegionCode, Name = r.Name }).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Save billing and shipping addresses.
    /// </summary>
    [HttpPost("addresses")]
    public async Task<IActionResult> SaveAddresses([FromBody] SaveAddressesRequestDto request, CancellationToken ct)
    {
        if (!TryAcquireCheckoutFlowRateLimit("addresses"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new SaveAddressesResponseDto
            {
                Success = false,
                Message = "Too many requests. Please wait a moment and try again."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new SaveAddressesResponseDto
            {
                Success = false,
                Message = "No basket found. Please add items to your cart first."
            });
        }

        // Honor active session pickup mode even if a headless client omits IsLocalPickup
        var addressSession = await GetSessionForAddressesAsync(basket, request, ct);
        if (!request.IsLocalPickup &&
            BasketPickup.IsChosenIn(addressSession) &&
            addressSession.SelectedPickupWarehouseId.HasValue)
        {
            request.IsLocalPickup = true;
        }

        // Validation (async to avoid sync-over-async settings reads and validate required regions) (H28, M32)
        var errors = await checkoutValidator.ValidateAddressRequestAsync(request, ct);
        if (errors.Count > 0)
        {
            return BadRequest(new SaveAddressesResponseDto
            {
                Success = false,
                Message = "Validation failed.",
                Errors = errors
            });
        }

        var addressEmail = await ResolveEmailAsync(request.Email, basket, ct);

        // Delegate to service (handles address mapping, calculation, DB save, and session updates)
        var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = addressEmail.Email,
            IsEmailOfMember = addressEmail.IsOfMember,
            BillingAddress = request.BillingAddress,
            ShippingAddress = request.ShippingAddress,
            ShippingSameAsBilling = request.ShippingSameAsBilling,
            AcceptsMarketing = request.AcceptsMarketing,
            HasExplicitMarketingPreference = request.HasExplicitMarketingPreference,
            Password = request.Password
        }, ct);

        if (!result.Success)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to save addresses.";

            return BadRequest(new SaveAddressesResponseDto
            {
                Success = false,
                Message = errorMessage
            });
        }

        logger.LogInformation("Addresses saved for basket {BasketId}", basket.Id);

        var activeSavedBasket = result.ResultObject!;
        var savedShippingAddress = activeSavedBasket.ShippingAddress;
        await ShowStorefrontOfSavedAddressAsync(activeSavedBasket, ct);

        // Retry any pending shareable discount link now that email and shipping country/market are known
        // (e.g. guest FirstOrderOnly or Market-scoped codes captured before checkout entry).
        if (pendingDiscountCodeService != null)
        {
            var updatedWithPending = await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                activeSavedBasket,
                savedShippingAddress?.CountryCode,
                ct);
            if (updatedWithPending != null)
            {
                activeSavedBasket = updatedWithPending;
            }
        }

        return Ok(new SaveAddressesResponseDto
        {
            Success = true,
            Message = "Addresses saved successfully.",
            Basket = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(activeSavedBasket, ct)),
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
    }

    /// <summary>
    /// After an address is saved the storefront follows the basket, when the store delivers to that country.
    /// </summary>
    private async Task ShowStorefrontOfSavedAddressAsync(Basket basket, CancellationToken ct)
    {
        var countryCode = basket.ShippingAddress?.CountryCode;
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return;
        }

        var countries = await checkoutService.GetAvailableCountriesAsync(new GetAvailableShippingCountriesParameters(), ct);
        if (countries is not { Count: > 0 } || countries.Any(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase)))
        {
            storefrontContext.ShowInCountryAndCurrencyOf(basket);
        }
    }

    /// <summary>
    /// Get address lookup configuration for the checkout UI.
    /// </summary>
    [HttpGet("address-lookup/config")]
    [ProducesResponseType<AddressLookupClientConfigDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAddressLookupConfig(CancellationToken ct)
    {
        var config = await addressLookupService.GetClientConfigAsync(null, ct);
        return Ok(config);
    }

    /// <summary>
    /// Get address lookup suggestions for a query.
    /// </summary>
    [HttpPost("address-lookup/suggestions")]
    [ProducesResponseType<AddressLookupSuggestionsResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetAddressLookupSuggestions(
        [FromBody] AddressLookupSuggestionsRequestDto request,
        CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Query))
        {
            return BadRequest(new AddressLookupSuggestionsResponseDto
            {
                Success = false,
                ErrorMessage = "Query is required."
            });
        }

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitKey = $"address-lookup:suggestions:{clientIp}";
        var rateLimitResult = rateLimiter.TryAcquire(
            rateLimitKey,
            MaxAddressLookupSuggestionsPerMinute,
            AddressLookupRateLimitWindow);

        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new AddressLookupSuggestionsResponseDto
            {
                Success = false,
                ErrorMessage = "Too many address lookup requests. Please try again shortly."
            });
        }

        var result = await addressLookupService.GetSuggestionsAsync(new AddressLookupSuggestionsParameters
        {
            Query = request.Query,
            CountryCode = request.CountryCode,
            Limit = request.Limit,
            SessionId = request.SessionId
        }, ct);

        var response = new AddressLookupSuggestionsResponseDto
        {
            Success = result.Success,
            ErrorMessage = result.ErrorMessage,
            Suggestions = result.Suggestions
                .Select(s => new AddressLookupSuggestionDto
                {
                    Id = s.Id,
                    Label = s.Label,
                    Description = s.Description
                })
                .ToList()
        };

        return Ok(response);
    }

    /// <summary>
    /// Resolve an address lookup suggestion into a full address.
    /// </summary>
    [HttpPost("address-lookup/resolve")]
    [ProducesResponseType<AddressLookupResolveResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResolveAddressLookup(
        [FromBody] AddressLookupResolveRequestDto request,
        CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Id))
        {
            return BadRequest(new AddressLookupResolveResponseDto
            {
                Success = false,
                ErrorMessage = "Address id is required."
            });
        }

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitKey = $"address-lookup:resolve:{clientIp}";
        var rateLimitResult = rateLimiter.TryAcquire(
            rateLimitKey,
            MaxAddressLookupResolvesPerMinute,
            AddressLookupRateLimitWindow);

        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new AddressLookupResolveResponseDto
            {
                Success = false,
                ErrorMessage = "Too many address lookup requests. Please try again shortly."
            });
        }

        var result = await addressLookupService.ResolveAddressAsync(new AddressLookupResolveParameters
        {
            Id = request.Id!,
            CountryCode = request.CountryCode,
            SessionId = request.SessionId
        }, ct);

        AddressLookupAddressDto? addressDto = null;
        if (result.Address != null)
        {
            addressDto = new AddressLookupAddressDto
            {
                Company = result.Address.Company,
                AddressOne = result.Address.AddressOne,
                AddressTwo = result.Address.AddressTwo,
                TownCity = result.Address.TownCity,
                CountyState = result.Address.CountyState,
                RegionCode = result.Address.RegionCode,
                PostalCode = result.Address.PostalCode,
                Country = result.Address.Country,
                CountryCode = result.Address.CountryCode
            };
        }

        return Ok(new AddressLookupResolveResponseDto
        {
            Success = result.Success,
            ErrorMessage = result.ErrorMessage,
            Address = addressDto
        });
    }

    /// <summary>
    /// Apply a discount code to the basket.
    /// </summary>
    [HttpPost("discount/apply")]
    public async Task<IActionResult> ApplyDiscount([FromBody] ApplyDiscountRequestDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return BadRequest(new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "Discount code is required."
            });
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var ipRateLimit = rateLimiter.TryAcquire($"discount-code-ip:{clientIp}", 15, TimeSpan.FromMinutes(1));
        if (!ipRateLimit.IsAllowed)
        {
            logger.LogWarning("Discount code IP rate limit exceeded for IP {ClientIp}", clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "Too many discount code attempts. Please try again later."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "No basket found."
            });
        }

        if (QuotedBasket.IsQuote(basket))
        {
            return BadRequest(new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Discounts cannot be modified."
            });
        }

        // Capture display-currency discount before the operation for analytics delta
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayDiscountBefore = checkoutDtoMapper.MapBasketToDto(basket, displayContext).DisplayDiscount;

        const int maxConcurrencyRetries = 3;
        Core.Shared.Models.CrudResult<Core.Checkout.Models.Basket> result = new();
        Core.Checkout.Models.Basket? updatedBasket = null;
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                currentBasket = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, ct);
                if (currentBasket == null)
                {
                    return BadRequest(new ApplyDiscountResponseDto
                    {
                        Success = false,
                        Message = "No basket found."
                    });
                }
            }

            result = await checkoutDiscountService.ApplyDiscountCodeAsync(
                currentBasket,
                request.Code.Trim(),
                currentBasket.ShippingAddress?.CountryCode,
                ct);

            if (!result.Success)
            {
                var errorMessage = result.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? "Failed to apply discount code.";

                if (errorMessage.Contains("Too many discount code attempts", StringComparison.OrdinalIgnoreCase))
                {
                    return StatusCode(StatusCodes.Status429TooManyRequests, new ApplyDiscountResponseDto
                    {
                        Success = false,
                        Message = errorMessage
                    });
                }

                return BadRequest(new ApplyDiscountResponseDto
                {
                    Success = false,
                    Message = errorMessage
                });
            }

            // Persist updated basket to DB and update per-request cache
            updatedBasket = result.ResultObject;
            if (updatedBasket == null)
            {
                break;
            }

            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = updatedBasket }, ct);
                checkoutSessionService.CacheBasket(updatedBasket);
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} was modified concurrently while applying discount code {Code} (attempt {Attempt}). Reloading.",
                    basket.Id, request.Code, attempt + 1);
            }
        }

        logger.LogInformation("Discount code {Code} applied to basket {BasketId}", request.Code, basket.Id);

        var basketDto = updatedBasket != null
            ? AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct))
            : null;
        var warnings = result.Messages
            .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => m.Message!)
            .Distinct()
            .ToList();

        return Ok(new ApplyDiscountResponseDto
        {
            Success = true,
            Message = "Discount applied successfully.",
            Basket = basketDto,
            DiscountDelta = Math.Abs((basketDto?.DisplayDiscount ?? 0m) - displayDiscountBefore),
            Warnings = warnings
        });
    }

    /// <summary>
    /// Unified checkout promo endpoint that cleanly accepts either a promotional discount code
    /// or a gift card code (with optional PIN), respecting HideGiftCardInputWhenUnused.
    /// </summary>
    [HttpPost("promo-code/apply")]
    [ProducesResponseType<ApplyPromoCodeResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ApplyPromoCodeResponseDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ApplyPromoCodeResponseDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ApplyPromoCode([FromBody] ApplyPromoCodeRequestDto request, CancellationToken ct)
    {
        var code = request.Code?.Trim();
        var pin = string.IsNullOrWhiteSpace(request.Pin) ? null : request.Pin.Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "Please enter a discount or gift card code."
            });
        }

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
        var ipRateLimit = rateLimiter.TryAcquire($"discount-code-ip:{clientIp}", 15, TimeSpan.FromMinutes(1));
        if (!ipRateLimit.IsAllowed)
        {
            logger.LogWarning("Unified promo code IP rate limit exceeded for IP {ClientIp}", clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "Too many code attempts. Please try again later."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "No items in basket."
            });
        }

        var isDraftLocked = QuotedBasket.IsQuote(basket);

        var runtimeCheckout = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Checkout
            : new CheckoutSettings();
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var hasActiveGiftCards = !runtimeCheckout.HideGiftCardInputWhenUnused ||
                                 (giftCardService != null && await giftCardService.HasActiveGiftCardsAsync(ct));
        var allowGiftCards = giftCardService != null &&
                             (!runtimeCheckout.HideGiftCardInputWhenUnused || hasActiveGiftCards || session.AppliedGiftCards.Count > 0);
        var allowCodeDiscounts = !isDraftLocked && (discountService == null || await discountService.HasActiveCodeDiscountsAsync(ct));

        // On draft-locked baskets, promotional discount codes remain locked, but gift card redemption is still allowed.
        if (isDraftLocked && !allowGiftCards)
        {
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Discounts cannot be modified."
            });
        }

        // If a PIN was supplied (or only gift cards are enabled / draft-locked), apply directly as a gift card.
        if (allowGiftCards && (isDraftLocked || !string.IsNullOrEmpty(pin) || !allowCodeDiscounts))
        {
            return await TryApplyGiftCardUnifiedAsync(basket, session, code, pin, clientIp, allowCodeDiscounts, ct: ct);
        }

        // Try promotional discount code first.
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayDiscountBefore = checkoutDtoMapper.MapBasketToDto(basket, displayContext).DisplayDiscount;

        const int maxConcurrencyRetries = 3;
        Core.Shared.Models.CrudResult<Core.Checkout.Models.Basket> discountResult = new();
        Core.Checkout.Models.Basket? updatedBasket = null;
        var currentBasket = basket;

        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                currentBasket = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, ct);
                if (currentBasket == null)
                {
                    return BadRequest(new ApplyPromoCodeResponseDto
                    {
                        Success = false,
                        Message = "No items in basket."
                    });
                }
            }

            discountResult = await checkoutDiscountService.ApplyDiscountCodeAsync(
                currentBasket,
                code,
                currentBasket.ShippingAddress?.CountryCode,
                ct);

            if (!discountResult.Success)
            {
                break;
            }

            updatedBasket = discountResult.ResultObject;
            if (updatedBasket == null)
            {
                break;
            }

            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = updatedBasket }, ct);
                checkoutSessionService.CacheBasket(updatedBasket);
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} modified concurrently while applying unified promo code {Code} (attempt {Attempt}).",
                    basket.Id, code, attempt + 1);
            }
        }

        if (discountResult.Success && updatedBasket != null)
        {
            var basketDto = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct));
            var warnings = discountResult.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList();

            return Ok(new ApplyPromoCodeResponseDto
            {
                Success = true,
                AppliedType = "discount",
                Message = "Discount applied successfully.",
                Basket = basketDto,
                DiscountDelta = Math.Abs((basketDto?.DisplayDiscount ?? 0m) - displayDiscountBefore),
                Warnings = warnings
            });
        }

        var discountError = discountResult.Messages
            .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
            ?? "Invalid discount code.";

        if (discountError.Contains("Too many discount code attempts", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = discountError
            });
        }

        // Only fall back to gift card when the discount code wasn't found (do NOT swallow real discount rule errors
        // like minimum spend, already applied, or ineligible items) AND gift cards are enabled.
        if (allowGiftCards && IsDiscountCodeNotFoundError(discountError))
        {
            return await TryApplyGiftCardUnifiedAsync(
                basket,
                session,
                code,
                pin,
                clientIp,
                allowCodeDiscounts,
                fallbackDiscountError: discountError,
                ct);
        }

        return BadRequest(new ApplyPromoCodeResponseDto
        {
            Success = false,
            Message = discountError
        });
    }

    private async Task<IActionResult> TryApplyGiftCardUnifiedAsync(
        Core.Checkout.Models.Basket basket,
        CheckoutSession session,
        string code,
        string? pin,
        string clientIp,
        bool bothEnabled,
        string? fallbackDiscountError = null,
        CancellationToken ct = default)
    {
        var gcRateLimit = rateLimiter.TryAcquire($"giftcard:{clientIp}", 10, TimeSpan.FromMinutes(1));
        if (!gcRateLimit.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "Too many code attempts. Please wait a minute and try again."
            });
        }

        var basketContainsGiftCard = basket.LineItems.Any(li => li.LineItemType == LineItemType.GiftCard);
        var check = await giftCardService!.CheckBalanceAsync(code, pin, ct);

        // When falling back from an unknown discount code while a gift card is being purchased,
        // only return the "cannot purchase gift card with gift card" message if the entered code
        // is actually a valid gift card (or the user explicitly supplied a PIN). Otherwise preserve
        // the discount/generic invalid code error instead of a misleading gift-card-purchase error.
        if (basketContainsGiftCard)
        {
            if (check.IsValid || !string.IsNullOrEmpty(pin))
            {
                return BadRequest(new ApplyPromoCodeResponseDto
                {
                    Success = false,
                    Message = "Gift cards cannot be used to purchase other gift cards."
                });
            }

            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = !string.IsNullOrWhiteSpace(fallbackDiscountError)
                    ? fallbackDiscountError
                    : "Invalid discount code."
            });
        }

        if (!check.IsValid || !check.GiftCardId.HasValue)
        {
            // Preserve anti-enumeration: never distinguish missing gift card vs missing PIN.
            var genericMessage = bothEnabled && string.IsNullOrEmpty(pin)
                ? "Code is invalid or expired. If using a PIN-protected gift card, enter the PIN and try again."
                : check.ErrorMessage ?? "Invalid gift card code.";
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = genericMessage
            });
        }

        var displayCtx = await storefrontContext.GetDisplayContextAsync(ct);
        var presentmentCurrency = displayCtx.CurrencyCode;
        if (!string.Equals(check.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = $"Gift card currency ({check.CurrencyCode}) does not match checkout currency ({presentmentCurrency})."
            });
        }

        var displayTotal = basket.GetDisplayAmounts(displayCtx, currencyService).Total;
        var hasSubscriptions = guardService?.BasketHasSubscriptionProducts(basket) == true;
        var isGuestOnly = await IsGuestOnlyCheckoutAsync(basket, ct: ct);
        var currentMember = isGuestOnly ? null : (memberManager != null ? await memberManager.GetCurrentMemberAsync() : null);
        var signedInCustomer = currentMember != null && customerService != null
            ? await customerService.GetByMemberKeyAsync(currentMember.Key, ct)
            : null;
        var validCustomer = signedInCustomer is { IsAnonymized: false } ? signedInCustomer : null;

        var (ownerPrunedCards, _) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(
            session.AppliedGiftCards,
            validCustomer?.Id);
        var appliedList = ownerPrunedCards
            .Where(g => g.GiftCardId != check.GiftCardId.Value &&
                        string.Equals(g.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var alreadyApplied = CheckoutGiftCardHelper.SumEffectiveCap(appliedList);
        var remainingBeforeThisCard = Math.Max(0m, currencyService.Round(displayTotal - alreadyApplied, presentmentCurrency));
        if (remainingBeforeThisCard <= 0m)
        {
            return BadRequest(new ApplyPromoCodeResponseDto
            {
                Success = false,
                Message = "Your order total is already fully covered."
            });
        }

        var appliedAmount = currencyService.Round(Math.Min(check.CurrentBalance, remainingBeforeThisCard), presentmentCurrency);
        appliedList.Add(new AppliedGiftCardSessionItem
        {
            GiftCardId = check.GiftCardId.Value,
            Code = code.ToUpperInvariant(),
            Pin = pin,
            MaskedCode = check.MaskedCode ?? giftCardService.MaskCode(code),
            CurrencyCode = check.CurrencyCode ?? presentmentCurrency,
            CardType = check.CardType,
            AppliedAmount = appliedAmount,
            AvailableBalance = check.CurrentBalance,
            MaxApplyAmount = null
        });

        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, appliedList, ct);

        var mapped = new List<AppliedGiftCardDto>(appliedList.Count);
        decimal displayGcTotal = 0m;
        var remainingDisplay = Math.Max(0m, displayTotal);
        foreach (var item in appliedList)
        {
            if (!string.Equals(item.CurrencyCode, presentmentCurrency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cardCap = item.MaxApplyAmount is > 0m
                ? Math.Min(item.MaxApplyAmount.Value, item.AvailableBalance > 0m ? item.AvailableBalance : item.MaxApplyAmount.Value)
                : (item.AvailableBalance > 0m ? item.AvailableBalance : item.AppliedAmount);
            var effective = currencyService.Round(Math.Min(Math.Max(0m, cardCap), remainingDisplay), presentmentCurrency);
            remainingDisplay = Math.Max(0m, currencyService.Round(remainingDisplay - effective, presentmentCurrency));
            displayGcTotal = currencyService.Round(displayGcTotal + effective, presentmentCurrency);

            var dispAvail = currencyService.Round(item.AvailableBalance, presentmentCurrency);
            mapped.Add(new AppliedGiftCardDto
            {
                GiftCardId = item.GiftCardId,
                MaskedCode = item.MaskedCode,
                CurrencyCode = item.CurrencyCode,
                CardType = item.CardType,
                AppliedAmount = effective,
                FormattedAppliedAmount = currencyService.FormatWithSymbol(effective, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
                AvailableBalance = dispAvail,
                FormattedAvailableBalance = currencyService.FormatWithSymbol(dispAvail, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces)
            });
        }

        var displayRemaining = Math.Max(0m, currencyService.Round(displayTotal - displayGcTotal, presentmentCurrency));
        AvailableStoreCreditDto? availableStoreCredit = null;
        if (!isGuestOnly && validCustomer != null)
        {
            var customerStoreCredits = await giftCardService.GetAvailableStoreCreditForCustomerAsync(
                validCustomer.Id,
                presentmentCurrency,
                ct);
            availableStoreCredit = CheckoutGiftCardHelper.BuildAvailableStoreCreditSummary(
                customerStoreCredits,
                mapped,
                basket,
                displayTotal,
                displayCtx,
                currencyService,
                hasSubscriptions);
        }

        var gcResult = new GiftCardCheckoutResultDto
        {
            Success = true,
            AppliedGiftCards = mapped,
            GiftCardTotal = displayGcTotal,
            FormattedGiftCardTotal = currencyService.FormatWithSymbol(displayGcTotal, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            RemainingBalanceDue = displayRemaining,
            FormattedRemainingBalanceDue = currencyService.FormatWithSymbol(displayRemaining, displayCtx.CurrencySymbol, displayCtx.DecimalPlaces),
            IsFullyCoveredByGiftCards = mapped.Count > 0 && displayRemaining <= 0m,
            AvailableStoreCredit = availableStoreCredit
        };

        return Ok(new ApplyPromoCodeResponseDto
        {
            Success = true,
            AppliedType = "gift_card",
            Message = "Gift card applied successfully.",
            GiftCardResult = gcResult
        });
    }

    private static bool IsDiscountCodeNotFoundError(string errorMessage) =>
        errorMessage.Contains("invalid discount code", StringComparison.OrdinalIgnoreCase) ||
        errorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Initialize single-page checkout with pre-selected country/state.
    /// Auto-calculates shipping and selects the cheapest option for each group.
    /// Used for single-page checkout and express checkout flows.
    /// </summary>
    [HttpPost("initialize")]
    public async Task<IActionResult> InitializeCheckout(
        [FromBody] InitializeCheckoutRequestDto request,
        CancellationToken ct)
    {
        if (!TryAcquireCheckoutFlowRateLimit("initialize"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "Too many requests. Please wait a moment and try again."
            });
        }

        if (string.IsNullOrWhiteSpace(request.CountryCode))
        {
            return BadRequest(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "Country code is required."
            });
        }

        var resolvedStateCode = !string.IsNullOrWhiteSpace(request.StateCode)
            ? request.StateCode
            : request.RegionCode;

        var currencyCookieName = StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.Currency, storeContext);
        var hasExplicitCurrencyCookie = Request.Cookies.ContainsKey(currencyCookieName);
        var availableInitCountries = await checkoutService.GetAvailableCountriesAsync(
            new GetAvailableShippingCountriesParameters(),
            ct);
        if (availableInitCountries is not { Count: > 0 } ||
            availableInitCountries.Any(c => c.Code.Equals(request.CountryCode.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            var resolvedInitCurrency = await storefrontContext.ResolveCurrencyForCountryAsync(request.CountryCode, ct);
            storefrontContext.SetShippingCountry(
                request.CountryCode,
                resolvedStateCode,
                resolvedInitCurrency?.CurrencyCode);
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "No items in basket."
            });
        }

        QuotedBasket.KeepCurrency(basket, storefrontContext);

        // Only pre-sync basket currency when the shopper explicitly selected a currency cookie;
        // otherwise let InitializeCheckoutAsync resolve the new country's currency and Market/PriceList first.
        if (hasExplicitCurrencyCookie)
        {
            var currencyCtx = await storefrontContext.GetCurrencyContextAsync(ct);
            basket = await checkoutService.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters
            {
                Basket = basket,
                CurrencyCode = currencyCtx.CurrencyCode,
                CurrencySymbol = currencyCtx.CurrencySymbol
            }, ct);
        }

        var initEmail = await ResolveEmailAsync(request.Email, basket, ct);
        var result = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = request.CountryCode,
            StateCode = resolvedStateCode,
            PostalCode = request.PostalCode,
            AutoSelectShipping = request.AutoSelectShipping,
            Email = initEmail.Email,
            IsEmailOfMember = initEmail.IsOfMember,
            PreviousShippingSelections = request.PreviousShippingSelections
        }, ct);

        if (result.Success &&
            result.ResultObject != null &&
            !hasExplicitCurrencyCookie &&
            !string.IsNullOrWhiteSpace(result.ResultObject.Basket.Currency))
        {
            storefrontContext.SetCurrency(result.ResultObject.Basket.Currency);
        }

        if (!result.Success)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to initialize checkout.";

            // Include basket (and any partial shippable groups) so frontend can display item-level shipping errors
            // The basket.Errors collection contains specific messages like "Product X cannot ship to Country Y"
            var errorResult = result.ResultObject;
            var errorDisplayContext = await storefrontContext.GetDisplayContextAsync(ct);
            var errorBasketDto = errorResult?.Basket != null
                ? await checkoutDtoMapper.MapBasketToDtoAsync(errorResult.Basket, errorDisplayContext, ct)
                : null;
            var partialGroups = errorResult?.GroupingResult?.Groups.Count > 0 && errorResult.Basket != null
                ? checkoutDtoMapper.MapOrderGroupsToDto(
                    errorResult.GroupingResult,
                    errorResult.AutoSelectedShippingOptions,
                    errorDisplayContext.ForQuote(errorResult.Basket),
                    errorResult.Basket.EffectiveShippingTaxRate)
                : [];

            var errorPickupLocations = checkoutDtoMapper.MapPickupLocationsToDto(
                errorResult?.GroupingResult?.AvailablePickupLocations,
                errorDisplayContext) ?? [];

            return UnprocessableEntity(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = errorMessage,
                Basket = errorBasketDto,
                ShippingGroups = partialGroups,
                CurrencyDecimalPlaces = errorDisplayContext.DecimalPlaces,
                HasPickupLocations = errorPickupLocations.Count > 0,
                PickupLocations = errorPickupLocations,
                Errors = result.Messages
                    .Where(m => m.ResultMessageType == ResultMessageType.Error)
                    .Select((m, i) => new { Key = $"error{i}", Value = m.Message ?? "Unknown error" })
                    .ToDictionary(x => x.Key, x => x.Value)
            });
        }

        var initResult = result.ResultObject!;
        var activeInitBasket = initResult.Basket;
        if (BasketPickup.GetLocation(activeInitBasket) != null)
        {
            // The order is collected there, whatever country the page started with
            storefrontContext.ShowInCountryAndCurrencyOf(activeInitBasket);
        }

        // Retry any pending shareable discount link now that country/market and email are initialized
        if (pendingDiscountCodeService != null)
        {
            var updatedWithPending = await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                activeInitBasket,
                request.CountryCode,
                ct);
            if (updatedWithPending != null)
            {
                activeInitBasket = updatedWithPending;
            }
        }

        // Get display context for tax-inclusive pricing
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayCurrencySymbol = displayContext.CurrencySymbol;

        var basketDisplayContext = displayContext.ForQuote(activeInitBasket);
        var shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
            initResult.GroupingResult,
            initResult.AutoSelectedShippingOptions,
            basketDisplayContext,
            activeInitBasket.EffectiveShippingTaxRate);
        var initPickupLocations = checkoutDtoMapper.MapPickupLocationsToDto(
            initResult.GroupingResult.AvailablePickupLocations,
            displayContext) ?? [];
        var initSession = await checkoutSessionService.GetSessionAsync(activeInitBasket.Id, ct);

        // Use basket's effective shipping tax rate for combined total when context rate is null (proportional mode)
        var effectiveContext = basketDisplayContext.ShippingTaxRate.HasValue
            ? basketDisplayContext
            : basketDisplayContext with { ShippingTaxRate = activeInitBasket.EffectiveShippingTaxRate };

        // Apply same tax-inclusive logic to combined shipping total for consistency
        var displayCombinedShippingTotal = QuotedBasket.IsQuote(activeInitBasket)
            ? activeInitBasket.GetDisplayAmounts(effectiveContext, currencyService).Shipping
            : DisplayCurrencyExtensions.GetDisplayShippingOptionCost(
                initResult.CombinedShippingTotal,
                effectiveContext,
                currencyService);

        var initBasketDto = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(activeInitBasket, displayContext, ct));
        return Ok(new InitializeCheckoutResponseDto
        {
            Success = true,
            Basket = initBasketDto,
            PendingDiscountCode = initBasketDto?.PendingDiscountCode,
            ShippingGroups = shippingGroups,
            CombinedShippingTotal = displayCombinedShippingTotal,
            FormattedCombinedShippingTotal = currencyConversion.Format(displayCombinedShippingTotal, displayCurrencySymbol, displayContext.DecimalPlaces),
            ShippingAutoSelected = initResult.ShippingAutoSelected,
            CurrencyDecimalPlaces = displayContext.DecimalPlaces,
            FulfillmentMode = string.Equals(initSession?.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ? "pickup" : "ship",
            HasPickupLocations = initPickupLocations.Count > 0,
            SelectedPickupWarehouseId = initSession?.SelectedPickupWarehouseId,
            PickupLocations = initPickupLocations,
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
    }

    /// <summary>
    /// Switch checkout fulfillment mode between standard parcel shipping ("ship") and
    /// Click &amp; Collect local pickup ("pickup"), optionally selecting a specific pickup warehouse.
    /// </summary>
    [HttpPost("fulfillment-mode")]
    [ProducesResponseType<InitializeCheckoutResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<InitializeCheckoutResponseDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<InitializeCheckoutResponseDto>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetFulfillmentMode(
        [FromBody] SetFulfillmentModeRequestDto request,
        CancellationToken ct = default)
    {
        if (!TryAcquireCheckoutFlowRateLimit("fulfillment-mode"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "Too many requests. Please wait a moment and try again."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "No items in basket."
            });
        }

        if (QuotedBasket.IsQuote(basket))
        {
            return BadRequest(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Fulfillment mode cannot be changed."
            });
        }

        var session = await BasketPickup.GetSessionAsync(checkoutSessionService, basket, ct);
        var result = await checkoutService.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = basket,
            Session = session,
            FulfillmentMode = request?.FulfillmentMode ?? "ship",
            PickupWarehouseId = request?.PickupWarehouseId
        }, ct);

        // Sync storefront shipping country/region cookie to the effective jurisdiction (pickup warehouse in pickup mode
        // or restored shipping address in ship mode) BEFORE resolving DisplayContext so tax-inclusive display stays accurate.
        var effectiveCountry = result.ResultObject?.Basket?.ShippingAddress?.CountryCode ?? session.ShippingAddress?.CountryCode;
        var effectiveRegion = result.ResultObject?.Basket?.ShippingAddress?.CountyState?.RegionCode ?? session.ShippingAddress?.CountyState?.RegionCode;
        if (!string.IsNullOrWhiteSpace(effectiveCountry))
        {
            storefrontContext.SetShippingCountry(effectiveCountry, effectiveRegion, (result.ResultObject?.Basket ?? basket).Currency);
        }

        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var payload = result.ResultObject;
        var mappedPickupLocations = checkoutDtoMapper.MapPickupLocationsToDto(
            payload?.GroupingResult?.AvailablePickupLocations,
            displayContext) ?? [];

        if (!result.Success)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Unable to update delivery method.";

            var errorBasketDto = payload?.Basket != null
                ? await checkoutDtoMapper.MapBasketToDtoAsync(payload.Basket, displayContext, ct)
                : null;
            var partialGroups = payload?.GroupingResult?.Groups.Count > 0 && payload.Basket != null
                ? checkoutDtoMapper.MapOrderGroupsToDto(
                    payload.GroupingResult,
                    payload.AutoSelectedShippingOptions,
                    displayContext.ForQuote(payload.Basket),
                    payload.Basket.EffectiveShippingTaxRate)
                : [];

            return UnprocessableEntity(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = errorMessage,
                Basket = errorBasketDto,
                ShippingGroups = partialGroups,
                CurrencyDecimalPlaces = displayContext.DecimalPlaces,
                FulfillmentMode = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ? "pickup" : "ship",
                HasPickupLocations = mappedPickupLocations.Count > 0,
                SelectedPickupWarehouseId = session.SelectedPickupWarehouseId,
                PickupLocations = mappedPickupLocations,
                Errors = result.Messages
                    .Where(m => m.ResultMessageType == ResultMessageType.Error)
                    .Select((m, i) => new { Key = $"error{i}", Value = m.Message ?? "Unknown error" })
                    .ToDictionary(x => x.Key, x => x.Value)
            });
        }

        var updatedBasket = payload!.Basket;
        var updatedBasketDisplayContext = displayContext.ForQuote(updatedBasket);
        var shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
            payload.GroupingResult,
            payload.AutoSelectedShippingOptions,
            updatedBasketDisplayContext,
            updatedBasket.EffectiveShippingTaxRate);

        var effectiveContext = updatedBasketDisplayContext.ShippingTaxRate.HasValue
            ? updatedBasketDisplayContext
            : updatedBasketDisplayContext with { ShippingTaxRate = updatedBasket.EffectiveShippingTaxRate };
        var displayCombinedShippingTotal = DisplayCurrencyExtensions.GetDisplayShippingOptionCost(
            payload.CombinedShippingTotal,
            effectiveContext,
            currencyService);

        var fulfillmentBasketDto = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct));
        return Ok(new InitializeCheckoutResponseDto
        {
            Success = true,
            Basket = fulfillmentBasketDto,
            PendingDiscountCode = fulfillmentBasketDto?.PendingDiscountCode,
            ShippingGroups = shippingGroups,
            CombinedShippingTotal = displayCombinedShippingTotal,
            FormattedCombinedShippingTotal = currencyConversion.Format(displayCombinedShippingTotal, displayContext.CurrencySymbol, displayContext.DecimalPlaces),
            ShippingAutoSelected = payload.ShippingAutoSelected,
            CurrencyDecimalPlaces = displayContext.DecimalPlaces,
            FulfillmentMode = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ? "pickup" : "ship",
            HasPickupLocations = mappedPickupLocations.Count > 0,
            SelectedPickupWarehouseId = session.SelectedPickupWarehouseId,
            PickupLocations = mappedPickupLocations,
            ShippingAddress = !string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase)
                ? checkoutDtoMapper.MapAddressToDto(session.ShippingAddress)
                : null,
            ShippingSameAsBilling = session.ShippingSameAsBilling,
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
    }

    /// <summary>
    /// Get shipping groups with available shipping options.
    /// Groups items by warehouse/fulfillment source with shipping options for each.
    /// </summary>
    [HttpGet("shipping-groups")]
    public async Task<IActionResult> GetShippingGroups(CancellationToken ct)
    {
        if (!TryAcquireCheckoutFlowRateLimit("shipping-groups"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new SelectShippingResponseDto
            {
                Success = false,
                Message = "Too many requests. Please wait a moment and try again."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new SelectShippingResponseDto
            {
                Success = false,
                Message = "No basket found."
            });
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var groupingResult = await checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = session
            },
            ct);

        if (!groupingResult.Success)
        {
            return UnprocessableEntity(new SelectShippingResponseDto
            {
                Success = false,
                Message = "Unable to determine shipping options.",
                Errors = groupingResult.Errors
                    .Select((e, i) => new { Key = $"error{i}", Value = e })
                    .ToDictionary(x => x.Key, x => x.Value)
            });
        }

        // Get display context for tax-inclusive pricing
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
            groupingResult,
            session.SelectedShippingOptions,
            displayContext.ForQuote(basket),
            basket.EffectiveShippingTaxRate,
            session.SelectedDeliveryDates);

        return Ok(new SelectShippingResponseDto
        {
            Success = true,
            Basket = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(basket, displayContext, ct)),
            ShippingGroups = shippingGroups
        });
    }

    /// <summary>
    /// Save shipping selections for each group.
    /// </summary>
    [HttpPost("shipping")]
    public async Task<IActionResult> SaveShippingSelections([FromBody] SelectShippingRequestDto request, CancellationToken ct)
    {
        if (!TryAcquireCheckoutFlowRateLimit("shipping"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new SelectShippingResponseDto
            {
                Success = false,
                Message = "Too many requests. Please wait a moment and try again."
            });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new SelectShippingResponseDto
            {
                Success = false,
                Message = "No basket found."
            });
        }

        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);

        // Get current groups to validate selections
        var groupingResult = await checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = session
            },
            ct);
        if (!groupingResult.Success)
        {
            return UnprocessableEntity(new SelectShippingResponseDto
            {
                Success = false,
                Message = "Unable to validate shipping options.",
                Errors = groupingResult.Errors
                    .Select((e, i) => new { Key = $"error{i}", Value = e })
                    .ToDictionary(x => x.Key, x => x.Value)
            });
        }

        var requestedSelections = request.Selections ?? [];

        if (QuotedBasket.IsQuote(basket) &&
            requestedSelections.Values.Any(Core.Shipping.Extensions.SelectionKeyExtensions.IsLocalPickup))
        {
            return BadRequest(new SelectShippingResponseDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Local pickup cannot be selected."
            });
        }

        // Validate that all groups have a valid shipping selection
        var errors = checkoutValidator.ValidateShippingSelections(groupingResult.Groups, requestedSelections);
        if (errors.Count > 0)
        {
            return UnprocessableEntity(new SelectShippingResponseDto
            {
                Success = false,
                Message = "Please select shipping for all items.",
                Errors = errors
            });
        }

        // Augment selections with WarehouseId and GroupId keys for stable lookups
        var augmentedSelections = checkoutValidator.AugmentShippingSelections(groupingResult.Groups, requestedSelections);

        // Delegate to service (handles calculation, discounts, DB save, and session updates)
        var saveResult = await checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = basket,
            Session = session,
            Selections = augmentedSelections,
            QuotedCosts = request.QuotedCosts,
            DeliveryDates = request.DeliveryDates
        }, ct);

        if (!saveResult.Success)
        {
            var errorMessage = saveResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to save shipping selections.";

            return UnprocessableEntity(new SelectShippingResponseDto
            {
                Success = false,
                Message = errorMessage
            });
        }

        var updatedBasket = saveResult.ResultObject!;
        logger.LogInformation("Shipping selections saved for basket {BasketId}", basket.Id);

        // Re-fetch groups with updated selections
        var updatedSession = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var updatedGroupingResult = await checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = updatedBasket,
                Session = updatedSession
            },
            ct);

        // Get display context for tax-inclusive pricing
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);

        return Ok(new SelectShippingResponseDto
        {
            Success = true,
            Message = "Shipping selections saved successfully.",
            Basket = AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct)),
            ShippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
                updatedGroupingResult,
                updatedSession.SelectedShippingOptions,
                displayContext.ForQuote(updatedBasket),
                updatedBasket.EffectiveShippingTaxRate,
                updatedSession.SelectedDeliveryDates),
            Warnings = saveResult.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
    }

    /// <summary>
    /// Remove a discount from the basket.
    /// </summary>
    [HttpDelete("discount/{discountId:guid}")]
    public async Task<IActionResult> RemoveDiscount(Guid discountId, CancellationToken ct)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "No basket found."
            });
        }

        if (QuotedBasket.IsQuote(basket))
        {
            return BadRequest(new ApplyDiscountResponseDto
            {
                Success = false,
                Message = "This checkout session is locked to a quoted draft order. Discounts cannot be modified."
            });
        }

        // Capture removed discount code so we can clear any matching pending shareable discount cookie.
        var removedCode = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         li.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.DiscountId, out var rawId) &&
                         Guid.TryParse(rawId.UnwrapJsonElement()?.ToString(), out var parsedId) &&
                         parsedId == discountId)
            .Select(li => li.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.DiscountCode, out var rawCode)
                ? rawCode.UnwrapJsonElement()?.ToString()?.Trim()
                : null)
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

        // Capture display-currency discount before the operation for analytics delta
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayDiscountBefore = checkoutDtoMapper.MapBasketToDto(basket, displayContext).DisplayDiscount;

        const int maxConcurrencyRetries = 3;
        Core.Shared.Models.CrudResult<Core.Checkout.Models.Basket> result = new();
        Core.Checkout.Models.Basket? updatedBasket = null;
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                currentBasket = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, ct);
                if (currentBasket == null)
                {
                    return BadRequest(new ApplyDiscountResponseDto
                    {
                        Success = false,
                        Message = "No basket found."
                    });
                }
            }

            result = await checkoutDiscountService.RemovePromotionalDiscountAsync(
                currentBasket,
                discountId,
                currentBasket.ShippingAddress?.CountryCode,
                ct);

            if (!result.Success)
            {
                var errorMessage = result.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? "Failed to remove discount.";

                return BadRequest(new ApplyDiscountResponseDto
                {
                    Success = false,
                    Message = errorMessage
                });
            }

            // Persist updated basket to DB and update per-request cache
            updatedBasket = result.ResultObject;
            if (updatedBasket == null)
            {
                break;
            }

            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = updatedBasket }, ct);
                checkoutSessionService.CacheBasket(updatedBasket);
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} was modified concurrently while removing discount {DiscountId} (attempt {Attempt}). Reloading.",
                    basket.Id, discountId, attempt + 1);
            }
        }

        if (!string.IsNullOrWhiteSpace(removedCode) &&
            pendingDiscountCodeService != null &&
            string.Equals(pendingDiscountCodeService.GetPendingCode(), removedCode, StringComparison.OrdinalIgnoreCase))
        {
            pendingDiscountCodeService.ClearPendingCode();
        }

        logger.LogInformation("Discount {DiscountId} removed from basket {BasketId}", discountId, basket.Id);

        var basketDto = updatedBasket != null
            ? AttachPendingDiscountCode(await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct))
            : null;

        return Ok(new ApplyDiscountResponseDto
        {
            Success = true,
            Message = "Discount removed successfully.",
            Basket = basketDto,
            DiscountDelta = Math.Abs((basketDto?.DisplayDiscount ?? 0m) - displayDiscountBefore),
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
    }

    /// <summary>
    /// Render terms/policy content by key.
    /// For "terms" and "privacy", content is sourced from DB-backed store policies.
    /// Other keys can map to ~/Views/Checkout/{Key}.cshtml (falling back to ~/App_Plugins/Merchello/Views/Checkout/{Key}.cshtml, PascalCase).
    /// </summary>
    [HttpGet("terms/{key}")]
    public async Task<IActionResult> GetTermsContent(
        string key,
        [FromServices] IRazorViewEngine razorViewEngine,
        [FromServices] IModelMetadataProvider modelMetadataProvider,
        [FromServices] ITempDataDictionaryFactory tempDataDictionaryFactory,
        [FromServices] IRichTextRenderer richTextRenderer,
        CancellationToken ct)
    {
        // Allow letters, digits, hyphens, and underscores (matching {key:Label} tokens) and convert safely to PascalCase view name
        var trimmedKey = key.Trim();
        if (string.IsNullOrEmpty(trimmedKey) || trimmedKey.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
        {
            return Ok(new { success = false, message = "Invalid terms key." });
        }

        var alphaOnly = new string(trimmedKey.Where(char.IsLetter).ToArray());
        if (string.IsNullOrEmpty(alphaOnly))
        {
            return Ok(new { success = false, message = "Invalid terms key." });
        }

        var normalizedKey = alphaOnly.ToLowerInvariant();
        string? missingPolicyMessage = null;

        // DB-backed policy content is the primary source of truth for checkout terms/privacy/refund/shipping policies;
        // falls back to ~/Views/Checkout/{ViewName}.cshtml when DB content is unconfigured.
        if (normalizedKey is "terms" or "privacy" or "refund" or "refundpolicy" or "returnpolicy" or "returns" or "shipping" or "shippingpolicy")
        {
            var policySlot = normalizedKey switch
            {
                "terms" => "terms",
                "privacy" => "privacy",
                "refund" or "refundpolicy" or "returnpolicy" or "returns" => "refund",
                _ => "shipping"
            };

            missingPolicyMessage = policySlot switch
            {
                "terms" => "Terms content has not been configured.",
                "privacy" => "Privacy content has not been configured.",
                "refund" => "Refund policy content has not been configured.",
                _ => "Shipping policy content has not been configured."
            };

            if (_storeSettingsService != null)
            {
                try
                {
                    var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
                    var richTextJson = policySlot switch
                    {
                        "terms" => runtime.Policies.TermsContent,
                        "privacy" => runtime.Policies.PrivacyContent,
                        "refund" => runtime.Policies.RefundPolicyContent,
                        _ => runtime.Policies.ShippingPolicyContent
                    };

                    if (!string.IsNullOrWhiteSpace(richTextJson))
                    {
                        var html = await richTextRenderer.RenderAsync(richTextJson);
                        return Ok(new { success = true, html = html.ToHtmlString() });
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to render DB policy content for key: {PolicyKey}", normalizedKey);
                    return Ok(new { success = false, message = "Failed to load policy content." });
                }
            }
        }

        // Convert key to safe PascalCase view name (e.g. "returnPolicy" or "return-policy" -> "ReturnPolicy")
        var segments = trimmedKey.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        var viewName = normalizedKey switch
        {
            "refund" or "refundpolicy" or "returnpolicy" or "returns" => "RefundPolicy",
            "shipping" or "shippingpolicy" => "ShippingPolicy",
            _ => string.Concat(segments.Select(s => char.ToUpperInvariant(s[0]) + s[1..]))
        };
        if (string.IsNullOrEmpty(viewName) || DisallowedTermsViewNames.Contains(viewName))
        {
            return Ok(new { success = false, message = missingPolicyMessage ?? "No terms view found." });
        }

        var viewResult = razorViewEngine.FindView(ControllerContext, $"Checkout/{viewName}", isMainPage: false);
        if (viewResult.View == null)
        {
            return Ok(new { success = false, message = missingPolicyMessage ?? "No terms view found." });
        }

        try
        {
            var viewData = new ViewDataDictionary(modelMetadataProvider, new ModelStateDictionary());
            var tempData = tempDataDictionaryFactory.GetTempData(HttpContext);
            var routeData = HttpContext.GetRouteData();
            var actionContext = new ActionContext(HttpContext, routeData, new ActionDescriptor());

            await using var writer = new StringWriter();
            var viewContext = new ViewContext(
                actionContext,
                viewResult.View,
                viewData,
                tempData,
                writer,
                new HtmlHelperOptions());

            await viewResult.View.RenderAsync(viewContext);
            return Ok(new { success = true, html = writer.ToString() });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to render terms view: {ViewName}", viewName);
            return Ok(new { success = false, message = "Failed to load terms content." });
        }
    }

    /// <summary>
    /// Saves customer order notes, delivery instructions, and gift options for the active checkout basket.
    /// </summary>
    [HttpPost("notes")]
    public async Task<IActionResult> SaveOrderNotes(
        [FromBody] SaveOrderNotesRequestDto request,
        CancellationToken ct)
    {
        if (!TryAcquireCheckoutFlowRateLimit("notes"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { success = false, message = "Too many requests. Please try again shortly." });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new { success = false, message = "Your basket is empty." });
        }

        var saveResult = await checkoutService.SaveOrderNotesAsync(new SaveOrderNotesParameters
        {
            Basket = basket,
            CustomerNote = request.CustomerNote,
            DeliveryInstructions = request.DeliveryInstructions,
            IsGift = request.IsGift,
            GiftMessage = request.GiftMessage
        }, ct);

        if (!saveResult.Success)
        {
            var errorMessage = saveResult.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to save order notes.";
            return BadRequest(new { success = false, message = errorMessage });
        }

        return Ok(new
        {
            success = true,
            customerNote = basket.CustomerNote,
            deliveryInstructions = basket.DeliveryInstructions,
            isGift = basket.IsGift,
            giftMessage = basket.GiftMessage
        });
    }

    #region Member Account Endpoints

    /// <summary>
    /// Check if an email has an existing member account.
    /// Always returns false to prevent user-enumeration attacks.
    /// The UI shows both sign-in and create-account options regardless.
    /// </summary>
    [HttpPost("check-email")]
    public Task<IActionResult> CheckEmail([FromBody] CheckEmailRequestDto request, CancellationToken ct)
    {
        return Task.FromResult<IActionResult>(Ok(new CheckEmailResultDto { HasExistingAccount = false }));
    }

    /// <summary>
    /// Check if a customer (by email) has exceeded their credit limit.
    /// Used to show a soft warning during checkout when Purchase Order is selected.
    /// Requires authentication — returns default for anonymous callers to prevent information disclosure.
    /// </summary>
    [HttpPost("credit-check")]
    public async Task<IActionResult> CreditCheck([FromBody] CheckEmailRequestDto request, CancellationToken ct)
    {
        var defaultResult = new CreditCheckResultDto { HasCreditLimit = false, CreditLimitExceeded = false };

        if (memberManager == null || !memberManager.IsLoggedIn())
        {
            return Ok(defaultResult);
        }

        var creditBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (await IsGuestOnlyCheckoutAsync(creditBasket, ct: ct))
        {
            return Ok(defaultResult);
        }

        if (string.IsNullOrWhiteSpace(request.Email) || !checkoutValidator.IsValidEmail(request.Email))
        {
            return Ok(defaultResult);
        }

        if (customerService == null || statementService == null)
        {
            return Ok(defaultResult);
        }

        // Only the holder of the customer's account who proved that this address is theirs may learn about its credit
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null ||
            !EmailAddressMatch.IsSame(member.Email, request.Email) ||
            !await checkoutMemberService.HasConfirmedEmailAsync(member.Key, request.Email, ct))
        {
            return Ok(defaultResult);
        }

        var customer = await customerService.GetByEmailAsync(request.Email, ct);
        if (customer?.MemberKey != member.Key ||
            customer is not { HasAccountTerms: true, CreditLimit: not null })
        {
            return Ok(defaultResult);
        }

        var balance = creditBasket == null
            ? await statementService.GetOutstandingBalanceAsync(customer.Id, ct)
            : await statementService.GetOutstandingBalanceDuringCheckoutAsync(customer.Id, creditBasket.Id, cancellationToken: ct);
        return Ok(new CreditCheckResultDto
        {
            HasCreditLimit = true,
            CreditLimitExceeded = balance.CreditLimitExceeded
        });
    }

    /// <summary>
    /// Validate a password against Umbraco's configured password requirements.
    /// Used for real-time validation during account creation.
    /// </summary>
    [HttpPost("validate-password")]
    public async Task<IActionResult> ValidatePassword([FromBody] ValidatePasswordRequestDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return Ok(new ValidatePasswordResultDto
            {
                IsValid = false,
                Errors = ["Password is required"]
            });
        }

        var result = await checkoutMemberService.ValidatePasswordAsync(request.Password, ct);
        return Ok(result);
    }

    /// <summary>
    /// Sign in with an existing member account during checkout.
    /// </summary>
    [HttpPost("sign-in")]
    public async Task<IActionResult> SignIn([FromBody] SignInRequestDto request, CancellationToken ct)
    {
        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (await IsGuestOnlyCheckoutAsync(currentBasket, ct: ct))
        {
            return BadRequest(new SignInResultDto
            {
                Success = false,
                ErrorMessage = "Account sign-in is disabled for guest-only checkout."
            });
        }

        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Ok(new SignInResultDto
            {
                Success = false,
                ErrorMessage = "Email and password are required"
            });
        }

        // Rate limit by IP first (short-circuit before allocating per-account buckets) to mitigate credential stuffing and bucket-eviction floods
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var ipRateLimit = rateLimiter.TryAcquire($"checkout-sign-in-ip:{clientIp}", 30, TimeSpan.FromMinutes(5));
        if (!ipRateLimit.IsAllowed)
        {
            logger.LogWarning("Checkout sign-in IP rate limit exceeded for IP {ClientIp}", clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new SignInResultDto
            {
                Success = false,
                ErrorMessage = "Too many sign-in attempts. Please try again later."
            });
        }

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var accountRateLimit = rateLimiter.TryAcquire($"checkout-sign-in:{clientIp}:{normalizedEmail}", 10, TimeSpan.FromMinutes(5));
        if (!accountRateLimit.IsAllowed)
        {
            logger.LogWarning("Checkout sign-in rate limit exceeded for IP {ClientIp}", clientIp);
            return StatusCode(StatusCodes.Status429TooManyRequests, new SignInResultDto
            {
                Success = false,
                ErrorMessage = "Too many sign-in attempts. Please try again later."
            });
        }

        // Read before the browser is the member's: from then on the basket is joined with theirs
        var guestBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var result = await checkoutMemberService.SignInAsync(request.Email, request.Password, ct);

        if (result.Success)
        {
            logger.LogInformation("Member signed in during checkout: {Email}", request.Email);
            result.AreDetailsRemoved = await RemoveDetailsOfSomeoneElseAsync(guestBasket, request, ct);

            // Link member to customer record only when it has no prior unverified history
            if (result.MemberKey.HasValue && customerService != null)
            {
                try
                {
                    var customer = await customerService.GetByMemberKeyAsync(result.MemberKey.Value, ct)
                        ?? await customerService.GetOrCreateByEmailAsync(
                            new GetOrCreateCustomerParameters { Email = request.Email }, ct);

                    // The record of an address that is only almost the same is somebody else's
                    if (!customer.MemberKey.HasValue && EmailAddressMatch.IsSame(customer.Email, request.Email))
                    {
                        if (await customerService.HasCustomerHistoryAsync(customer.Id, ct))
                        {
                            logger.LogWarning(
                                "Blocked auto-linking member {MemberKey} to unlinked guest customer {CustomerId} for email {Email} because the customer record has existing history.",
                                result.MemberKey, customer.Id, request.Email);
                        }
                        else
                        {
                            await customerService.UpdateAsync(new UpdateCustomerParameters
                            {
                                Id = customer.Id,
                                MemberKey = result.MemberKey
                            }, ct);
                            customer.MemberKey = result.MemberKey;
                            logger.LogInformation(
                                "Linked member {MemberKey} to customer {CustomerId} during sign-in",
                                result.MemberKey, customer.Id);
                        }
                    }

                    if (customer.MemberKey == result.MemberKey)
                    {
                        // Attach or merge the current guest basket to this signed-in customer immediately
                        var signedInBasket = await checkoutService.GetBasket(new GetBasketParameters
                        {
                            CustomerId = customer.Id,
                            AreDetailsOfCustomer = !result.AreDetailsRemoved
                        }, ct);
                        if (signedInBasket != null && pendingDiscountCodeService != null)
                        {
                            await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                                signedInBasket,
                                signedInBasket.ShippingAddress?.CountryCode,
                                ct);
                        }

                        // The checkout page opens in the country of the storefront, and would put that in the address the
                        // customer left in their basket
                        if (!string.IsNullOrWhiteSpace(signedInBasket?.ShippingAddress?.AddressOne) && !AgentBasket.IsAgentBasket(signedInBasket))
                        {
                            await ShowStorefrontOfSavedAddressAsync(signedInBasket, ct);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to link member to customer for {Email} during sign-in", request.Email);
                }
            }
        }

        return Ok(result);
    }

    /// <summary>
    /// Also for a member whose orders are not linked to the account yet: they keep the basket of the guest as it is.
    /// </summary>
    private async Task<bool> RemoveDetailsOfSomeoneElseAsync(Basket? guestBasket, SignInRequestDto request, CancellationToken ct)
    {
        if (guestBasket is not { CustomerId: null })
        {
            return false;
        }

        try
        {
            if (request.AreDetailsTypedHere)
            {
                await checkoutSessionService.SaveDetailsEmailAsync(
                    new SaveDetailsEmailParameters { BasketId = guestBasket.Id, Email = request.Email, IsSignIn = true }, ct);
                return false;
            }

            return await checkoutService.RemoveDetailsOfSomeoneElseAsync(
                new RemoveDetailsOfSomeoneElseParameters { BasketId = guestBasket.Id, Email = request.Email }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The member is signed in. Better an empty form than the address of somebody else.
            logger.LogError(ex, "Failed to remove what a guest typed in basket {BasketId} before a member signed in", guestBasket.Id);
            return true;
        }
    }

    /// <summary>
    /// Signs out the current member during checkout.
    /// </summary>
    [HttpPost("sign-out")]
    public async Task<IActionResult> SignOut(CancellationToken ct)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, _storeSettingsService, corsPolicyProvider, ct) is { } csrfError)
        {
            return csrfError;
        }

        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (await IsGuestOnlyCheckoutAsync(currentBasket, ct: ct))
        {
            return BadRequest(new
            {
                success = false,
                message = "Account sign-out is disabled for guest-only checkout."
            });
        }

        await checkoutMemberService.SignOutAsync(ct);
        if (currentBasket != null)
        {
            var session = await checkoutSessionService.GetSessionAsync(currentBasket.Id, ct);
            var (prunedCards, prunedChanged) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(session.AppliedGiftCards, currentCustomerId: null);
            if (prunedChanged)
            {
                await checkoutSessionService.SaveAppliedGiftCardsAsync(currentBasket.Id, prunedCards, ct);
            }
        }
        Response.Cookies.Delete(
            ConfirmationTokenCookieName,
            StorefrontCookieHelper.BuildDeleteOptions(
                _settings.Cookies,
                HttpContext,
                httpOnly: true,
                defaultSameSite: SameSiteMode.Strict));
        Response.Cookies.Delete(
            BasketCookieName,
            StorefrontCookieHelper.BuildDeleteOptions(
                _settings.Cookies,
                HttpContext,
                httpOnly: true));
        SetAsideBasketCookie.Delete(HttpContext, _settings.Cookies, storeContext);
        Response.Cookies.Delete(
            StorefrontCookieHelper.ResolveCookieName(QuotedBasket.OwnCartCookie, storeContext),
            StorefrontCookieHelper.BuildDeleteOptions(
                _settings.Cookies,
                HttpContext,
                httpOnly: true));
        HttpContext.Items.Remove("merchello:Basket");
        logger.LogInformation("Member signed out during checkout");
        return Ok(new { success = true });
    }

    /// <summary>
    /// Request a password reset email.
    /// Always returns success to prevent email enumeration attacks.
    /// </summary>
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequestDto request, CancellationToken ct)
    {
        // Rate limit by IP address to prevent abuse
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitKey = $"forgot-password:{clientIp}";
        var rateLimitResult = rateLimiter.TryAcquire(rateLimitKey, 5, TimeSpan.FromMinutes(15));

        if (!rateLimitResult.IsAllowed)
        {
            // Still return success to prevent enumeration, but log
            logger.LogWarning("Rate limit exceeded for password reset from IP: {IP}", clientIp);
            return Ok(new ForgotPasswordResultDto());
        }

        if (string.IsNullOrWhiteSpace(request.Email))
        {
            return Ok(new ForgotPasswordResultDto());
        }

        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (await IsGuestOnlyCheckoutAsync(currentBasket, ct: ct))
        {
            logger.LogDebug("Suppressed checkout password reset request under GuestOnly policy.");
            return Ok(new ForgotPasswordResultDto());
        }

        var result = await checkoutMemberService.InitiatePasswordResetAsync(
            request.Email.Trim(),
            request.ResetBaseUrl,
            ct);

        return Ok(result);
    }

    /// <summary>
    /// Validate a password reset token.
    /// </summary>
    [HttpPost("validate-reset-token")]
    public async Task<IActionResult> ValidateResetToken([FromBody] ValidateResetTokenRequestDto request, CancellationToken ct)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire(
            $"checkout-reset-validate:{clientIp}",
            MaxResetTokenAttemptsPerMinute,
            TimeSpan.FromMinutes(1));
        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new ValidateResetTokenResultDto
            {
                IsValid = false,
                ErrorMessage = "Too many attempts. Please try again later."
            });
        }

        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Token))
        {
            return Ok(new ValidateResetTokenResultDto
            {
                IsValid = false,
                ErrorMessage = "Invalid or expired reset link."
            });
        }

        var result = await checkoutMemberService.ValidateResetTokenAsync(request.Email, request.Token, ct);
        return Ok(result);
    }

    /// <summary>
    /// Reset password using a valid token.
    /// </summary>
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequestDto request, CancellationToken ct)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire(
            $"checkout-reset-password:{clientIp}",
            MaxResetTokenAttemptsPerMinute,
            TimeSpan.FromMinutes(1));
        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new ResetPasswordResultDto
            {
                Success = false,
                ErrorMessage = "Too many attempts. Please try again later."
            });
        }

        if (string.IsNullOrWhiteSpace(request.Email) ||
            string.IsNullOrWhiteSpace(request.Token) ||
            string.IsNullOrWhiteSpace(request.NewPassword))
        {
            return BadRequest(new ResetPasswordResultDto
            {
                Success = false,
                ErrorMessage = "All fields are required."
            });
        }

        var result = await checkoutMemberService.ResetPasswordAsync(
            new ResetPasswordParameters
            {
                Email = request.Email,
                Token = request.Token,
                NewPassword = request.NewPassword
            },
            ct);

        return Ok(result);
    }

    #endregion

    #region Cart Recovery

    /// <summary>
    /// Capture email early for abandoned cart recovery.
    /// Call this on email field blur/change to start tracking immediately.
    /// </summary>
    [HttpPost("capture-email")]
    public async Task<IActionResult> CaptureEmail([FromBody] CheckEmailRequestDto request, CancellationToken ct)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire($"checkout-capture:{clientIp}", MaxCaptureAttemptsPerMinute, RecoveryRateLimitWindow);
        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(429, new
            {
                success = false,
                message = "Too many requests. Please try again shortly.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            });
        }

        if (!checkoutValidator.IsValidEmail(request.Email))
        {
            return BadRequest(new { success = false, message = "Invalid email format." });
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new { success = false, message = "No items in basket." });
        }

        var (email, isEmailOfMember) = await ResolveEmailAsync(request.Email.Trim(), basket, ct);

        // Somebody else can have typed the rest, on a shared computer
        var detailsEmail = DetailsOwner.FindEmail(await checkoutSessionService.GetSessionAsync(basket.Id, ct), basket, email);
        if (detailsEmail.Length > 0)
        {
            await checkoutSessionService.SaveDetailsEmailAsync(
                new SaveDetailsEmailParameters { BasketId = basket.Id, Email = detailsEmail }, ct);
        }

        // Save email to checkout session for payment initialization
        await checkoutSessionService.SaveEmailAsync(basket.Id, email, ct);

        if (AgentBasket.KeepsEmail(basket, isEmailOfMember))
        {
            return Ok(new { success = true });
        }

        // Save email to basket for persistence across sessions (reload & re-apply on concurrent basket edits)
        const int maxConcurrencyRetries = 3;
        var currentBasket = basket;
        for (var attempt = 0; attempt < maxConcurrencyRetries; attempt++)
        {
            if (attempt > 0)
            {
                currentBasket = await checkoutService.GetBasketByIdAsync(
                    new GetBasketByIdParameters { BasketId = basket.Id }, ct);
                if (currentBasket == null || currentBasket.LineItems.Count == 0)
                {
                    return BadRequest(new { success = false, message = "No items in basket." });
                }
            }

            currentBasket.BillingAddress.Email = email;
            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = currentBasket }, ct);
                basket = currentBasket;
                break;
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException) when (attempt < maxConcurrencyRetries - 1)
            {
                logger.LogWarning(
                    "Basket {BasketId} was modified concurrently while capturing email (attempt {Attempt}). Reloading.",
                    basket.Id, attempt + 1);
            }
        }

        // Track for abandoned checkout (optional service)
        if (abandonedCheckoutService != null)
        {
            await abandonedCheckoutService.TrackCheckoutActivityAsync(basket, email, ct);
        }

        logger.LogDebug("Email captured for basket: {BasketId}", basket.Id);

        return Ok(new { success = true });
    }

    /// <summary>
    /// A page that collects the order says so. When the session of the browser has ended since, the basket still knows where.
    /// </summary>
    private Task<CheckoutSession> GetSessionForAddressesAsync(Basket basket, SaveAddressesRequestDto request, CancellationToken ct) =>
        request.IsLocalPickup
            ? BasketPickup.GetSessionAsync(checkoutSessionService, basket, ct)
            : checkoutSessionService.GetSessionAsync(basket.Id, ct);

    /// <summary>
    /// Capture address data early for persistence.
    /// Call this on address field blur to auto-save as user enters data.
    /// </summary>
    [HttpPost("capture-address")]
    public async Task<IActionResult> CaptureAddress([FromBody] SaveAddressesRequestDto request, CancellationToken ct)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire($"checkout-capture:{clientIp}", MaxCaptureAttemptsPerMinute, RecoveryRateLimitWindow);
        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(429, new
            {
                success = false,
                message = "Too many requests. Please try again shortly.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            });
        }

        try
        {
            var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
            if (basket == null || basket.LineItems.Count == 0)
            {
                return BadRequest(new { success = false, message = "No items in basket." });
            }

            await GetSessionForAddressesAsync(basket, request, ct);
            var (previousCountry, previousCurrency) = (basket.ShippingAddress?.CountryCode, basket.Currency);
            var addressEmail = await ResolveEmailAsync(request.Email, basket, ct);
            var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
            {
                Basket = basket,
                Email = addressEmail.Email,
                IsEmailOfMember = addressEmail.IsOfMember,
                BillingAddress = request.BillingAddress,
                ShippingAddress = request.ShippingAddress,
                ShippingSameAsBilling = request.ShippingSameAsBilling,
                AcceptsMarketing = request.AcceptsMarketing,
                HasExplicitMarketingPreference = request.HasExplicitMarketingPreference,
                IsPartial = true
            }, ct);

            if (!result.Success)
            {
                var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to capture address.";
                return BadRequest(new { success = false, message });
            }

            if (result.ResultObject is { } captured &&
                (!string.Equals(previousCurrency, captured.Currency, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(previousCountry, captured.ShippingAddress?.CountryCode, StringComparison.OrdinalIgnoreCase)))
            {
                await ShowStorefrontOfSavedAddressAsync(captured, ct);
            }

            if (result.ResultObject != null && pendingDiscountCodeService != null)
            {
                await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                    result.ResultObject,
                    result.ResultObject.ShippingAddress?.CountryCode,
                    ct);
            }

            logger.LogDebug("Address captured for basket: {BasketId}", basket.Id);

            return Ok(new { success = true });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing address");
            return StatusCode(500, new { success = false, message = "Failed to capture address." });
        }
    }

    /// <summary>
    /// Obsolete, use <c>POST</c>. Restores a basket like <see cref="RestoreRecoveredBasket"/> for the scripts and servers
    /// of headless shops that call this address. Whoever opens or previews it (a person, a mail scanner, a prefetch)
    /// changes nothing and goes to the page of the link, which has a button. A page of another address must send
    /// <c>X-Requested-With</c> or <c>X-Merchello-Csrf</c>, like for the <c>POST</c>.
    /// </summary>
    [HttpGet("recover/{token}")]
    public async Task<IActionResult> RecoverBasket(string token, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var hasCustomHeader = StorefrontCsrfValidator.IsCustomHeaderOfScript(Request);
        if (!hasCustomHeader && !RecoveryLinkGetRequest.IsFromScriptOrServer(Request))
        {
            var (_, error) = await ValidateRecoveryAsync(token, ct);
            return error ??
                Redirect(StoreRoutingHelper.BuildCheckoutUrl(HttpContext, $"recover/{Uri.EscapeDataString(token)}"));
        }

        if (!hasCustomHeader &&
            await RecoveryLinkGetRequest.ValidateOriginAsync(HttpContext, _storeSettingsService, corsPolicyProvider, ct) is { } originError)
        {
            return originError;
        }

        if (rateLimiter.TryAcquire("notice:cart-recovery-get", 1, RecoveryGetNoticeInterval).IsAllowed)
        {
            logger.LogWarning(
                "A client restores baskets with GET {Address}. That still works, but it is obsolete: send a POST with the " +
                "X-Requested-With header instead. This is logged once.",
                "/api/merchello/checkout/recover/{token}");
        }

        // As before: a customer's checkout does not count as recovered by a GET from a device where they are not signed in.
        return await RestoreRecoveredBasketAsync(token, countsCopyAsRecovered: false, ct);
    }

    /// <summary>
    /// Restore a basket from an abandoned cart recovery token. The items of a basket the visitor already has are kept.
    /// </summary>
    [HttpPost("recover/{token}")]
    public async Task<IActionResult> RestoreRecoveredBasket(string token, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (await StorefrontCsrfValidator.ValidateAsync(
                HttpContext, _storeSettingsService, corsPolicyProvider, ct, isCustomHeaderEnough: true) is { } csrfError)
        {
            return csrfError;
        }

        return await RestoreRecoveredBasketAsync(token, countsCopyAsRecovered: true, ct);
    }

    /// <param name="token">The token of the recovery link.</param>
    /// <param name="countsCopyAsRecovered">
    /// Whether the checkout counts as recovered when the visitor gets a copy of a customer's basket.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<IActionResult> RestoreRecoveredBasketAsync(string token, bool countsCopyAsRecovered, CancellationToken ct)
    {
        var (validatedBasket, error) = await ValidateRecoveryAsync(token, ct);
        if (error != null)
        {
            return error;
        }

        var isGuestOnlyRecovery = await IsGuestOnlyCheckoutAsync(validatedBasket, ct: ct);
        var isOwnerAuthenticated = false;
        if (!isGuestOnlyRecovery && validatedBasket!.CustomerId.HasValue && memberManager != null && memberManager.IsLoggedIn())
        {
            var currentMember = await memberManager.GetCurrentMemberAsync();
            if (currentMember != null && customerService != null)
            {
                var signedInCustomer = await customerService.GetByMemberKeyAsync(currentMember.Key, ct);
                isOwnerAuthenticated = signedInCustomer != null && signedInCustomer.Id == validatedBasket.CustomerId.Value;
            }
        }

        // Protect saved street/phone/email PII and B2B TaxExempt privileges when an unauthenticated device
        // or different logged-in member opens a customer-owned recovery link: they get a copy of the items
        // and the original customer basket stays as it is.
        var isUnownedCustomerBasket = validatedBasket!.CustomerId.HasValue && !isOwnerAuthenticated;
        var restored = await RecoveryLinkRestorer.RestoreAsync(
            token,
            validatedBasket,
            isUnownedCustomerBasket,
            countsCopyAsRecovered,
            abandonedCheckoutService!,
            checkoutService,
            checkoutSessionService,
            ct);
        if (restored.Basket == null)
        {
            return NotFound(new { success = false, message = restored.ErrorMessage });
        }

        var basket = restored.Basket;
        EnsureBasketCookie(basket);
        storefrontContext.ShowInCountryAndCurrencyOf(basket);

        // Check availability of recovered items (stock may have changed since abandonment)
        var availability = await storefrontContext.GetBasketAvailabilityAsync(
            basket.LineItems,
            basket.ShippingAddress?.CountryCode,
            basket.ShippingAddress?.CountyState?.RegionCode,
            ct);

        // Build a lookup of line items by ID for enriching availability info
        var lineItemLookup = basket.LineItems.ToDictionary(li => li.Id);

        var unavailableItems = availability.Items
            .Where(i => !i.CanShipToLocation || !i.HasStock)
            .Select(i =>
            {
                lineItemLookup.TryGetValue(i.LineItemId, out var lineItem);
                return new
                {
                    lineItemId = i.LineItemId,
                    sku = lineItem?.Sku,
                    name = lineItem?.Name,
                    hasStock = i.HasStock,
                    canShipToLocation = i.CanShipToLocation,
                    statusMessage = i.StatusMessage
                };
            })
            .ToList();

        // Return the recovered basket as a checkout basket DTO
        var basketDto = await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(basket, ct);
        return Ok(new
        {
            success = true,
            message = unavailableItems.Count > 0
                ? "Your basket has been restored, but some items may no longer be available."
                : isUnownedCustomerBasket && !isGuestOnlyRecovery
                    ? "Your basket has been restored. Sign in to use your saved shipping and billing details."
                    : "Your basket has been restored.",
            basket = basketDto,
            hasUnavailableItems = unavailableItems.Count > 0,
            unavailableItems,
            warnings = restored.HasSetAsideBasket
                ? [.. restored.Warnings, RestoredRecoveryBasket.SetAsideBasketWarning]
                : restored.Warnings
        });
    }

    /// <summary>
    /// Checks a recovery token without changing anything.
    /// </summary>
    private async Task<(Basket? Basket, IActionResult? Error)> ValidateRecoveryAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (null, BadRequest(new { success = false, message = "Recovery token is required." }));
        }

        // Rate limit by IP address
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire(
            $"cart-recovery:{clientIp}", MaxRecoveryAttemptsPerMinute, RecoveryRateLimitWindow);
        if (!rateLimitResult.IsAllowed)
        {
            return (null, StatusCode(429, new
            {
                success = false,
                message = "Too many recovery attempts. Please try again later.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            }));
        }

        if (abandonedCheckoutService == null)
        {
            return (null, StatusCode(503, new { success = false, message = "Cart recovery service is not available." }));
        }

        var validationResult = await abandonedCheckoutService.ValidateRecoveryTokenAsync(token, ct);
        return validationResult?.ResultObject is { } basket
            ? (basket, null)
            : (null, NotFound(new
            {
                success = false,
                message = validationResult?.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket."
            }));
    }

    /// <summary>
    /// Validate a recovery token without restoring the basket.
    /// </summary>
    [HttpGet("recover/{token}/validate")]
    public async Task<IActionResult> ValidateRecoveryToken(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return BadRequest(new { valid = false, message = "Recovery token is required." });
        }

        // Rate limit by IP address
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitKey = $"cart-recovery:{clientIp}";
        var rateLimitResult = rateLimiter.TryAcquire(rateLimitKey, MaxRecoveryAttemptsPerMinute, RecoveryRateLimitWindow);

        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(429, new
            {
                valid = false,
                message = "Too many recovery attempts. Please try again later.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            });
        }

        if (abandonedCheckoutService == null)
        {
            return StatusCode(503, new { valid = false, message = "Cart recovery service is not available." });
        }

        var abandonedCheckout = await abandonedCheckoutService.GetByRecoveryTokenAsync(token, ct);

        if (abandonedCheckout == null)
        {
            return Ok(new { valid = false, message = "Invalid recovery link." });
        }

        if (abandonedCheckout.RecoveryTokenExpiresUtc < DateTime.UtcNow)
        {
            return Ok(new { valid = false, message = "This recovery link has expired." });
        }

        if (abandonedCheckout.Status == AbandonedCheckoutStatus.Expired)
        {
            return Ok(new { valid = false, message = "This recovery link has expired." });
        }

        if (abandonedCheckout.Status == AbandonedCheckoutStatus.Converted)
        {
            return Ok(new { valid = false, message = "This checkout has already been completed." });
        }

        if (!abandonedCheckout.BasketId.HasValue ||
            !await abandonedCheckoutService.HasValidBasketAsync(abandonedCheckout.BasketId.Value, ct))
        {
            return Ok(new { valid = false, message = "The basket for this checkout no longer exists." });
        }

        if (await abandonedCheckoutService.ValidateRecoveryTokenAsync(token, ct) is { ResultObject: null } refused)
        {
            return Ok(new { valid = false, message = refused.Messages.FirstOrDefault()?.Message });
        }

        var formattedRecoveryTotal = !string.IsNullOrWhiteSpace(abandonedCheckout.CurrencyCode)
            ? currencyService.FormatAmount(abandonedCheckout.BasketTotal, abandonedCheckout.CurrencyCode)
            : (abandonedCheckout.CurrencySymbol ?? "") + abandonedCheckout.BasketTotal.ToString("N2");

        return Ok(new
        {
            valid = true,
            basketTotal = abandonedCheckout.BasketTotal,
            formattedTotal = formattedRecoveryTotal,
            itemCount = abandonedCheckout.ItemCount,
            customerEmail = AbandonedCheckoutService.MaskEmail(abandonedCheckout.Email)
        });
    }

    /// <summary>
    /// Unsubscribes a customer from abandoned-cart recovery emails using a signed token (for headless SPAs).
    /// </summary>
    [HttpPost("recover/unsubscribe")]
    public async Task<IActionResult> UnsubscribeRecovery([FromBody] RecoveryUnsubscribeRequestDto request, CancellationToken ct)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitResult = rateLimiter.TryAcquire($"cart-unsubscribe:{clientIp}", MaxRecoveryAttemptsPerMinute, RecoveryRateLimitWindow);
        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(429, new
            {
                success = false,
                message = "Too many requests. Please try again later.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            });
        }

        if (abandonedCheckoutService == null)
        {
            return StatusCode(503, new { success = false, message = "Cart recovery service is not available." });
        }

        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return BadRequest(new { success = false, message = "Unsubscribe token is required." });
        }

        var result = await abandonedCheckoutService.UnsubscribeAsync(request.Token, ct);
        if (!result.Success)
        {
            return BadRequest(new { success = false, message = result.Message });
        }

        return Ok(new
        {
            success = true,
            message = result.Message,
            maskedEmail = result.MaskedEmail
        });
    }

    private bool TryAcquireCheckoutFlowRateLimit(string bucket)
    {
        var ip = HttpContext?.Connection.RemoteIpAddress?.ToString();
        if (string.IsNullOrWhiteSpace(ip))
        {
            ip = "unknown";
        }

        var result = rateLimiter.TryAcquire($"checkout-flow:{bucket}:{ip}", MaxCheckoutFlowRequestsPerMinute, TimeSpan.FromMinutes(1));
        return result.IsAllowed;
    }

    private void EnsureBasketCookie(Basket basket)
    {
        // Always set the basket cookie during recovery so logged-out devices (e.g., mobile)
        // can load a previously logged-in customer's recovered basket.
        Response.Cookies.Append(
            BasketCookieName,
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                _settings.Cookies,
                HttpContext,
                expires: DateTimeOffset.UtcNow.AddDays(30),
                httpOnly: true));
    }

    #endregion

    /// <summary>
    /// Resolves the canonical email for the current request.
    /// For authenticated members (outside strict GuestOnly mode), returns the member's email (defense in depth).
    /// For guests and strict GuestOnly checkouts, returns the request email as-is.
    /// </summary>
    private async Task<(string Email, bool IsOfMember)> ResolveEmailAsync(string? requestEmail, Basket? basket, CancellationToken ct)
    {
        if (await IsGuestOnlyCheckoutAsync(basket, ct: ct))
        {
            return (requestEmail ?? "", false);
        }

        if (memberManager != null && memberManager.IsLoggedIn())
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null && !string.IsNullOrWhiteSpace(member.Email))
                return (member.Email, true);
        }

        return (requestEmail ?? "", false);
    }

    private async Task<bool> IsGuestOnlyCheckoutAsync(
        Basket? basket = null,
        Invoice? invoice = null,
        CancellationToken ct = default)
    {
        if (_storeSettingsService != null)
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (runtime.Checkout.GuestCheckoutPolicy != GuestCheckoutPolicy.GuestOnly)
            {
                return false;
            }

            if (HasSubscriptionLineItem(basket) || HasSubscriptionLineItem(invoice))
            {
                return false;
            }

            if (HasDigitalLineItem(invoice))
            {
                return false;
            }

            if (basket is { LineItems.Count: > 0 } &&
                await checkoutService.BasketHasDigitalProductsAsync(
                    new BasketHasDigitalProductsParameters { Basket = basket },
                    ct))
            {
                return false;
            }

            return true;
        }

        return guardService != null &&
               await guardService.IsGuestOnlyCheckoutAsync(basket, invoice, cancellationToken: ct);
    }

    private static bool HasSubscriptionLineItem(Basket? basket) =>
        basket?.LineItems.Any(IsSubscriptionLineItem) == true;

    private static bool HasSubscriptionLineItem(Invoice? invoice) =>
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(IsSubscriptionLineItem) == true;

    private static bool IsSubscriptionLineItem(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.IsSubscription, out var value) &&
        value.UnwrapJsonElement() is var unwrapped &&
        (unwrapped is true || (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed));

    private static bool HasDigitalLineItem(Invoice? invoice) =>
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(li => li.IncludesDownload()) == true;

    /// <summary>
    /// Returns saved billing/shipping addresses for the signed-in Umbraco Member so checkout can pre-fill addresses.
    /// Returns an empty list for anonymous guests, strict GuestOnly checkouts, or members without a linked customer record.
    /// </summary>
    [HttpGet("saved-addresses")]
    [ProducesResponseType<List<Core.Customers.Dtos.CustomerAddressDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSavedAddresses(CancellationToken ct = default)
    {
        if (memberManager == null || customerService == null || customerAddressService == null)
        {
            return Ok(new List<Core.Customers.Dtos.CustomerAddressDto>());
        }

        var currentBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (await IsGuestOnlyCheckoutAsync(currentBasket, ct: ct))
        {
            return Ok(new List<Core.Customers.Dtos.CustomerAddressDto>());
        }

        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null)
        {
            return Ok(new List<Core.Customers.Dtos.CustomerAddressDto>());
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        if (customer == null)
        {
            return Ok(new List<Core.Customers.Dtos.CustomerAddressDto>());
        }

        var addresses = await customerAddressService.GetByCustomerIdAsync(customer.Id, ct);
        return Ok(addresses);
    }
}
