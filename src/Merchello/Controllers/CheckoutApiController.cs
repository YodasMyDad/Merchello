using Merchello.Core;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Parameters;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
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
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Extensions;
using Merchello.Filters;
using Merchello.Services;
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
    IStoreContext? storeContext = null) : ControllerBase
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private string BasketCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext);
    private string ConfirmationTokenCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ConfirmationToken, storeContext);

    private const int MaxRecoveryAttemptsPerMinute = 10;
    private const int MaxCaptureAttemptsPerMinute = 30;
    private static readonly TimeSpan RecoveryRateLimitWindow = TimeSpan.FromMinutes(1);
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

        return Ok(state);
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

        if (invoice != null && guardService != null && !guardService.IsInvoiceInActiveStore(invoice))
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
                ExchangeRate = currencyContext.ExchangeRate
            });
        }

        return Ok(await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(basket, ct));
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

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return BadRequest(new SaveAddressesResponseDto
            {
                Success = false,
                Message = "No basket found. Please add items to your cart first."
            });
        }

        // Delegate to service (handles address mapping, calculation, DB save, and session updates)
        var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = await ResolveEmailAsync(request.Email, basket, ct),
            BillingAddress = request.BillingAddress,
            ShippingAddress = request.ShippingAddress,
            ShippingSameAsBilling = request.ShippingSameAsBilling,
            AcceptsMarketing = request.AcceptsMarketing,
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

        var savedShippingAddress = result.ResultObject?.ShippingAddress;
        if (savedShippingAddress != null && !string.IsNullOrWhiteSpace(savedShippingAddress.CountryCode))
        {
            storefrontContext.SetShippingCountry(
                savedShippingAddress.CountryCode,
                savedShippingAddress.CountyState?.RegionCode);
        }

        return Ok(new SaveAddressesResponseDto
        {
            Success = true,
            Message = "Addresses saved successfully.",
            Basket = await checkoutDtoMapper.MapBasketToDtoWithCurrencyAsync(result.ResultObject!, ct),
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .Distinct()
                .ToList()
        });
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

        if (basket.GetProtectedExtendedData().TryGetValue(Core.Constants.ExtendedDataKeys.DraftOrderId, out var draftVal) &&
            !string.IsNullOrWhiteSpace(draftVal))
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

        var basketDto = updatedBasket != null ? await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct) : null;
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
        storefrontContext.SetShippingCountry(request.CountryCode, resolvedStateCode);

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null || basket.LineItems.Count == 0)
        {
            return BadRequest(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = "No items in basket."
            });
        }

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

        var result = await checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = request.CountryCode,
            StateCode = resolvedStateCode,
            PostalCode = request.PostalCode,
            AutoSelectShipping = request.AutoSelectShipping,
            Email = await ResolveEmailAsync(request.Email, basket, ct),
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
                    errorDisplayContext,
                    errorResult.Basket.EffectiveShippingTaxRate)
                : [];

            return UnprocessableEntity(new InitializeCheckoutResponseDto
            {
                Success = false,
                Message = errorMessage,
                Basket = errorBasketDto,
                ShippingGroups = partialGroups,
                CurrencyDecimalPlaces = errorDisplayContext.DecimalPlaces,
                Errors = result.Messages
                    .Where(m => m.ResultMessageType == ResultMessageType.Error)
                    .Select((m, i) => new { Key = $"error{i}", Value = m.Message ?? "Unknown error" })
                    .ToDictionary(x => x.Key, x => x.Value)
            });
        }

        var initResult = result.ResultObject!;

        // Get display context for tax-inclusive pricing
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayCurrencySymbol = displayContext.CurrencySymbol;

        var shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
            initResult.GroupingResult,
            initResult.AutoSelectedShippingOptions,
            displayContext,
            initResult.Basket.EffectiveShippingTaxRate);

        // Use basket's effective shipping tax rate for combined total when context rate is null (proportional mode)
        var effectiveContext = displayContext.ShippingTaxRate.HasValue
            ? displayContext
            : displayContext with { ShippingTaxRate = initResult.Basket.EffectiveShippingTaxRate };

        // Apply same tax-inclusive logic to combined shipping total for consistency
        var displayCombinedShippingTotal = DisplayCurrencyExtensions.GetDisplayShippingOptionCost(
            initResult.CombinedShippingTotal,
            effectiveContext,
            currencyService);

        return Ok(new InitializeCheckoutResponseDto
        {
            Success = true,
            Basket = await checkoutDtoMapper.MapBasketToDtoAsync(initResult.Basket, displayContext, ct),
            ShippingGroups = shippingGroups,
            CombinedShippingTotal = displayCombinedShippingTotal,
            FormattedCombinedShippingTotal = currencyConversion.Format(displayCombinedShippingTotal, displayCurrencySymbol, displayContext.DecimalPlaces),
            ShippingAutoSelected = initResult.ShippingAutoSelected,
            CurrencyDecimalPlaces = displayContext.DecimalPlaces,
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
            displayContext,
            basket.EffectiveShippingTaxRate,
            session.SelectedDeliveryDates);

        return Ok(new SelectShippingResponseDto
        {
            Success = true,
            Basket = await checkoutDtoMapper.MapBasketToDtoAsync(basket, displayContext, ct),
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
            Basket = await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct),
            ShippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
                updatedGroupingResult,
                updatedSession.SelectedShippingOptions,
                displayContext,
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

        if (basket.GetProtectedExtendedData().TryGetValue(Core.Constants.ExtendedDataKeys.DraftOrderId, out var draftVal) &&
            !string.IsNullOrWhiteSpace(draftVal))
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

        logger.LogInformation("Discount {DiscountId} removed from basket {BasketId}", discountId, basket.Id);

        var basketDto = updatedBasket != null ? await checkoutDtoMapper.MapBasketToDtoAsync(updatedBasket, displayContext, ct) : null;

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

        // Verify the authenticated member owns this email
        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null || !string.Equals(member.Email, request.Email, StringComparison.OrdinalIgnoreCase))
        {
            return Ok(defaultResult);
        }

        var customer = await customerService.GetByEmailAsync(request.Email, ct);
        if (customer is not { HasAccountTerms: true, CreditLimit: not null })
        {
            return Ok(defaultResult);
        }

        var balance = await statementService.GetOutstandingBalanceAsync(customer.Id, ct);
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

        var result = await checkoutMemberService.SignInAsync(request.Email, request.Password, ct);

        if (result.Success)
        {
            logger.LogInformation("Member signed in during checkout: {Email}", request.Email);

            // Link member to customer record only when it has no prior unverified history
            if (result.MemberKey.HasValue && customerService != null)
            {
                try
                {
                    var customer = await customerService.GetByMemberKeyAsync(result.MemberKey.Value, ct)
                        ?? await customerService.GetOrCreateByEmailAsync(
                            new GetOrCreateCustomerParameters { Email = request.Email }, ct);

                    if (!customer.MemberKey.HasValue)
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
                        await checkoutService.GetBasket(new GetBasketParameters { CustomerId = customer.Id }, ct);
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
    /// Signs out the current member during checkout.
    /// </summary>
    [HttpPost("sign-out")]
    public async Task<IActionResult> SignOut(CancellationToken ct)
    {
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

        var email = await ResolveEmailAsync(request.Email.Trim(), basket, ct);

        // Save email to checkout session for payment initialization
        await checkoutSessionService.SaveEmailAsync(basket.Id, email, ct);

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

            var previousCurrency = basket.Currency;
            var result = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
            {
                Basket = basket,
                Email = await ResolveEmailAsync(request.Email, basket, ct),
                BillingAddress = request.BillingAddress,
                ShippingAddress = request.ShippingAddress,
                ShippingSameAsBilling = request.ShippingSameAsBilling,
                AcceptsMarketing = request.AcceptsMarketing,
                IsPartial = true
            }, ct);

            if (!result.Success)
            {
                var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to capture address.";
                return BadRequest(new { success = false, message });
            }

            if (result.ResultObject != null &&
                !string.IsNullOrWhiteSpace(result.ResultObject.Currency) &&
                !string.Equals(previousCurrency, result.ResultObject.Currency, StringComparison.OrdinalIgnoreCase))
            {
                storefrontContext.SetCurrency(result.ResultObject.Currency);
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
    /// Restore a basket from an abandoned cart recovery token.
    /// </summary>
    [HttpGet("recover/{token}")]
    public async Task<IActionResult> RecoverBasket(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return BadRequest(new { success = false, message = "Recovery token is required." });
        }

        // Rate limit by IP address
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateLimitKey = $"cart-recovery:{clientIp}";
        var rateLimitResult = rateLimiter.TryAcquire(rateLimitKey, MaxRecoveryAttemptsPerMinute, RecoveryRateLimitWindow);

        if (!rateLimitResult.IsAllowed)
        {
            return StatusCode(429, new
            {
                success = false,
                message = "Too many recovery attempts. Please try again later.",
                retryAfterSeconds = rateLimitResult.RetryAfter?.TotalSeconds
            });
        }

        if (abandonedCheckoutService == null)
        {
            return StatusCode(503, new { success = false, message = "Cart recovery service is not available." });
        }

        // Validate recovery token read-only BEFORE checking ownership so unauthenticated prefetchers/scanners
        // never overwrite a member's live basket or prematurely mark AbandonedCheckout as Recovered.
        var validationResult = await abandonedCheckoutService.ValidateRecoveryTokenAsync(token, ct);
        if (validationResult?.ResultObject == null)
        {
            var errorMessage = validationResult?.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket.";
            return NotFound(new { success = false, message = errorMessage });
        }

        var validatedBasket = validationResult.ResultObject;
        var isGuestOnlyRecovery = await IsGuestOnlyCheckoutAsync(validatedBasket, ct: ct);
        var isOwnerAuthenticated = false;
        if (!isGuestOnlyRecovery && validatedBasket.CustomerId.HasValue && memberManager != null && memberManager.IsLoggedIn())
        {
            var currentMember = await memberManager.GetCurrentMemberAsync();
            if (currentMember != null && customerService != null)
            {
                var signedInCustomer = await customerService.GetByMemberKeyAsync(currentMember.Key, ct);
                isOwnerAuthenticated = signedInCustomer != null && signedInCustomer.Id == validatedBasket.CustomerId.Value;
            }
        }

        var isUnownedCustomerBasket = validatedBasket.CustomerId.HasValue && !isOwnerAuthenticated;

        // Protect saved street/phone/email PII and B2B TaxExempt privileges when an unauthenticated device
        // or different logged-in member opens a customer-owned recovery link: clone into a fresh guest basket
        // without mutating the original customer basket or marking the abandoned checkout as Recovered.
        Basket basket;
        if (isUnownedCustomerBasket)
        {
            basket = await checkoutService.CloneRecoveredBasketForGuestAsync(validatedBasket, ct);
        }
        else
        {
            var result = await abandonedCheckoutService.RestoreBasketFromRecoveryAsync(token, ct);
            if (result.ResultObject == null)
            {
                var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket.";
                return NotFound(new { success = false, message = errorMessage });
            }

            basket = result.ResultObject;
        }

        // Refresh catalog prices, totals, and promotional discounts
        var recoveryWarnings = await checkoutService.RefreshRecoveredBasketAsync(basket, ct);

        // Sync restored addresses into session
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = basket.BillingAddress ?? new Address(),
            Shipping = basket.ShippingAddress ?? new Address(),
            SameAsBilling = string.IsNullOrWhiteSpace(basket.ShippingAddress?.AddressOne) ||
                            string.Equals(basket.BillingAddress?.AddressOne, basket.ShippingAddress?.AddressOne, StringComparison.OrdinalIgnoreCase),
            PreserveExistingMarketingPreference = true,
            HasExplicitMarketingPreference = false
        }, ct);

        EnsureBasketCookie(basket);
        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode))
        {
            storefrontContext.SetShippingCountry(
                basket.ShippingAddress.CountryCode,
                basket.ShippingAddress.CountyState?.RegionCode);
        }

        // Restore the recovered basket's explicit display currency (takes precedence over country default)
        if (!string.IsNullOrWhiteSpace(basket.Currency))
        {
            storefrontContext.SetCurrency(basket.Currency);
        }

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
            warnings = recoveryWarnings
        });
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
    private async Task<string> ResolveEmailAsync(string? requestEmail, Basket? basket, CancellationToken ct)
    {
        if (await IsGuestOnlyCheckoutAsync(basket, ct: ct))
        {
            return requestEmail ?? "";
        }

        if (memberManager != null && memberManager.IsLoggedIn())
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member != null && !string.IsNullOrWhiteSpace(member.Email))
                return member.Email;
        }

        return requestEmail ?? "";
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
        invoice?.Orders?.SelectMany(o => o.LineItems ?? []).Any(li =>
            li.ExtendedData.TryGetValue("IsDigital", out var value) &&
            value.UnwrapJsonElement() is var unwrapped &&
            (unwrapped is true || (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed))) == true;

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
