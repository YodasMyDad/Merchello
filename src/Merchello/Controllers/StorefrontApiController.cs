using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Locality.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Routing;
using Merchello.Services;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

/// <summary>
/// API controller for storefront operations (basket, country/currency, availability).
/// </summary>
[ApiController]
[Route("api/merchello/storefront")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class StorefrontApiController(
    ICheckoutService checkoutService,
    ICheckoutDiscountService checkoutDiscountService,
    IStorefrontContextService storefrontContext,
    IProductService productService,
    ILocationsService locationsService,
    ICurrencyService currencyService,
    IStorefrontDtoMapper storefrontDtoMapper,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IMemberManager? memberManager = null,
    IMarketService? marketService = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null,
    ICustomLineItemFileService? customLineItemFileService = null,
    IRateLimiter? rateLimiter = null,
    ICheckoutSessionService? checkoutSessionService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPublishedMediaCache? mediaCache = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null,
    ICustomerService? customerService = null,
    IPendingDiscountCodeService? pendingDiscountCodeService = null,
    ICorsPolicyProvider? corsPolicyProvider = null) : ControllerBase
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private string? PeekPendingDiscountCode(IEnumerable<string?>? appliedCodes = null)
    {
        var pending = pendingDiscountCodeService?.GetPendingCode();
        if (string.IsNullOrWhiteSpace(pending))
        {
            return null;
        }

        if (appliedCodes != null && appliedCodes.Any(c => string.Equals(c, pending, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return pending;
    }

    private async Task<string> GetStoreCurrencySymbolAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.CurrencySymbol;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello.CurrencySymbol;
    }

    private async Task<bool> IsActiveBasketDraftLockedAsync(CancellationToken ct)
    {
        return QuotedBasket.IsQuote(await checkoutService.GetBasket(new GetBasketParameters(), ct));
    }

    /// <summary>
    /// Add item to basket
    /// </summary>
    [HttpPost("basket/add")]
    public async Task<IActionResult> AddToBasket([FromBody] AddToBasketDto request, CancellationToken ct)
    {
        if (request.Quantity <= 0 || request.Quantity > Core.Constants.Basket.MaxLineItemQuantity)
        {
            var invalidQuantityCtx = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                request.Quantity <= 0
                    ? "Quantity must be greater than zero."
                    : $"Quantity cannot exceed {Core.Constants.Basket.MaxLineItemQuantity}.",
                null,
                await GetStoreCurrencySymbolAsync(ct),
                invalidQuantityCtx));
        }

        // Key the fresh-basket flood limiter on whether a basket actually resolves: a junk or stale basket
        // cookie still makes AddToBasket mint a new basket, so cookie presence alone must not bypass the limit.
        var hasResolvableBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct) != null;
        if (!hasResolvableBasket && rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            var basketCreateLimit = rateLimiter.TryAcquire(
                $"storefront-basket-create-ip:{clientIp}",
                60,
                TimeSpan.FromMinutes(1));
            if (!basketCreateLimit.IsAllowed)
            {
                var rateLimitedCtx = await storefrontContext.GetDisplayContextAsync(ct);
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    storefrontDtoMapper.MapBasketOperationResult(
                        false,
                        "Too many requests. Please try again later.",
                        null,
                        await GetStoreCurrencySymbolAsync(ct),
                        rateLimitedCtx));
            }
        }

        if (await IsActiveBasketDraftLockedAsync(ct))
        {
            var lockedCtx = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                "This checkout session is locked to a quoted draft order. Clear the basket to start a new cart.",
                null,
                await GetStoreCurrencySymbolAsync(ct),
                lockedCtx));
        }

        // Use centralized service for adding products with addons
        var result = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = request.ProductId,
            Quantity = request.Quantity,
            Addons = request.Addons.ToList(),
            CustomProperties = request.CustomProperties,
            SellingPlanId = request.SellingPlanId
        }, ct);

        if (!result.Success)
        {
            var errorDisplayContext = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(
                storefrontDtoMapper.MapBasketOperationResult(
                    false,
                    result.ErrorMessage ?? "Failed to add item to basket",
                    null,
                    await GetStoreCurrencySymbolAsync(ct),
                    errorDisplayContext));
        }

        // Apply Google auto discount if active (from middleware cookie), matches active store, and matches this product
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;
        if (result.Basket != null
            && result.ProductLineItem?.Sku != null
            && HttpContext?.Items["MerchelloGoogleAutoDiscount"] is GoogleAutoDiscountActiveDto googleDiscount
            && googleDiscount.CheckoutExpiryUtc > DateTime.UtcNow
            && (!activeStoreId.HasValue || !googleDiscount.StoreId.HasValue || googleDiscount.StoreId.Value == activeStoreId.Value)
            && string.Equals(googleDiscount.OfferId, result.ProductLineItem.ProductId?.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            var location = await storefrontContext.GetShippingLocationAsync(ct);
            var countryCode = !string.IsNullOrWhiteSpace(result.Basket.ShippingAddress?.CountryCode)
                ? result.Basket.ShippingAddress.CountryCode
                : location?.CountryCode;

            var discountResult = await checkoutDiscountService.ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
            {
                Basket = result.Basket,
                LinkedSku = result.ProductLineItem.Sku,
                ParentLineItemId = result.ProductLineItem.Id,
                DiscountPercentage = googleDiscount.DiscountPercentage,
                DiscountedPrice = googleDiscount.DiscountedPrice > 0 ? googleDiscount.DiscountedPrice : null,
                CurrencyCode = googleDiscount.CurrencyCode,
                DiscountCode = googleDiscount.DiscountCode,
                OfferId = googleDiscount.OfferId,
                CountryCode = countryCode
            }, ct);

            if (discountResult.Success && discountResult.ResultObject != null)
            {
                result = AddProductWithAddonsResult.Successful(
                    discountResult.ResultObject,
                    result.ProductLineItem,
                    result.AddonLineItems);
            }
        }

        // Auto-apply any pending shareable discount code captured via /discount/{code} or ?discount=
        if (result.Basket != null && pendingDiscountCodeService != null)
        {
            var location = await storefrontContext.GetShippingLocationAsync(ct);
            var countryCode = !string.IsNullOrWhiteSpace(result.Basket.ShippingAddress?.CountryCode)
                ? result.Basket.ShippingAddress.CountryCode
                : location?.CountryCode;
            var discountedBasket = await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                result.Basket,
                countryCode,
                ct);
            if (discountedBasket != null)
            {
                result = AddProductWithAddonsResult.Successful(
                    discountedBasket,
                    result.ProductLineItem!,
                    result.AddonLineItems);
            }
        }

        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var addResultDto = storefrontDtoMapper.MapBasketOperationResult(
            true,
            "Added to basket",
            result.Basket,
            await GetStoreCurrencySymbolAsync(ct),
            displayContext);
        addResultDto.PendingDiscountCode = PeekPendingDiscountCode();
        return Ok(addResultDto);
    }

    /// <summary>
    /// Get full basket with all line items
    /// </summary>
    [HttpGet("basket")]
    public async Task<IActionResult> GetBasket(
        CancellationToken ct,
        [FromQuery] bool includeAvailability = false,
        [FromQuery] string? countryCode = null,
        [FromQuery] string? regionCode = null)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var isTaxExempt = await ResolveAuthenticatedBasketTaxExemptionAsync(basket, ct);

        if (!includeAvailability || basket == null || basket.LineItems.Count == 0)
        {
            var dto = storefrontDtoMapper.MapBasket(
                basket,
                displayContext,
                await GetStoreCurrencySymbolAsync(ct),
                availability: null,
                isTaxExempt: isTaxExempt);
            await PopulateLineItemImagesAsync(basket, dto, ct);
            await storefrontDtoMapper.PopulateRenewalShippingAsync(dto, basket, ct);

            // Enrich line items with live backorder/pre-order flags even when full availability map is omitted
            // (so mini-cart and headless consumers display accurate backorder badges without extra query params).
            if (basket != null && basket.LineItems.Count > 0)
            {
                var liveAvailability = await storefrontContext.GetBasketAvailabilityAsync(
                    basket.LineItems,
                    countryCode,
                    regionCode,
                    ct);
                if (liveAvailability?.Items != null && liveAvailability.Items.Count > 0)
                {
                    var availByLineId = liveAvailability.Items.ToDictionary(i => i.LineItemId);
                    foreach (var itemDto in dto.Items)
                    {
                        if (availByLineId.TryGetValue(itemDto.Id, out var itemAvail))
                        {
                            itemDto.IsBackorder = itemAvail.IsBackorder;
                            itemDto.IsPreOrder = itemAvail.IsPreOrder;
                            itemDto.ExpectedReleaseDateUtc = itemAvail.ExpectedReleaseDateUtc;
                        }
                    }
                }
            }

            dto.PendingDiscountCode = PeekPendingDiscountCode(dto.AppliedDiscounts.Select(d => d.Code));
            return Ok(dto);
        }

        var availability = await storefrontContext.GetBasketAvailabilityAsync(
            basket.LineItems,
            countryCode,
            regionCode,
            ct);

        var dtoWithAvailability = storefrontDtoMapper.MapBasket(
            basket,
            displayContext,
            await GetStoreCurrencySymbolAsync(ct),
            availability,
            isTaxExempt);
        await PopulateLineItemImagesAsync(basket, dtoWithAvailability, ct);
        await storefrontDtoMapper.PopulateRenewalShippingAsync(dtoWithAvailability, basket, ct);
        dtoWithAvailability.PendingDiscountCode = PeekPendingDiscountCode(dtoWithAvailability.AppliedDiscounts.Select(d => d.Code));
        return Ok(dtoWithAvailability);
    }

    private async Task<bool?> ResolveAuthenticatedBasketTaxExemptionAsync(
        Basket? basket,
        CancellationToken ct)
    {
        if (basket == null || basket.LineItems.Count == 0)
        {
            return null;
        }

        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Core.Constants.ExtendedDataKeys.IsTaxExempt, out var rawExempt) &&
            bool.TryParse(rawExempt, out var parsedExempt))
        {
            return parsedExempt;
        }

        if (customerService == null ||
            memberManager == null ||
            !basket.CustomerId.HasValue ||
            basket.CustomerId.Value == Guid.Empty)
        {
            return null;
        }

        var member = await memberManager.GetCurrentMemberAsync();
        if (member == null || member.Key == Guid.Empty)
        {
            return null;
        }

        var customer = await customerService.GetByMemberKeyAsync(member.Key, ct);
        if (customer == null || customer.Id != basket.CustomerId.Value || customer.IsAnonymized)
        {
            return null;
        }

        return customer.TaxExempt;
    }

    private async Task PopulateLineItemImagesAsync(
        Core.Checkout.Models.Basket? basket,
        StorefrontBasketDto dto,
        CancellationToken ct)
    {
        if (basket == null || basket.LineItems.Count == 0 || dto.Items.Count == 0)
        {
            return;
        }

        var productIdByLineId = new Dictionary<Guid, Guid>();
        foreach (var lineItem in basket.LineItems)
        {
            if (lineItem.Id != Guid.Empty && lineItem.ProductId is Guid productId && productId != Guid.Empty)
            {
                productIdByLineId.TryAdd(lineItem.Id, productId);
            }
        }

        if (productIdByLineId.Count == 0)
        {
            return;
        }

        var imagesByProductId = await productService.GetProductImagesAsync(productIdByLineId.Values.Distinct(), ct);
        if (imagesByProductId == null || imagesByProductId.Count == 0)
        {
            return;
        }

        foreach (var item in dto.Items)
        {
            if (productIdByLineId.TryGetValue(item.Id, out var productId) &&
                imagesByProductId.TryGetValue(productId, out var rawImage))
            {
                item.ImageUrl = StorefrontMediaUrlResolver.Resolve(
                    rawImage,
                    mediaCache,
                    mediaService,
                    mediaUrlGenerators,
                    width: 240,
                    height: 240);
            }
        }
    }

    /// <summary>
    /// Get basket item count
    /// </summary>
    [HttpGet("basket/count")]
    public async Task<IActionResult> GetBasketCount(CancellationToken ct)
    {
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        return Ok(storefrontDtoMapper.MapBasketCount(basket, await GetStoreCurrencySymbolAsync(ct), displayContext));
    }

    /// <summary>
    /// Update line item quantity
    /// </summary>
    [HttpPost("basket/update")]
    public async Task<IActionResult> UpdateQuantity([FromBody] UpdateQuantityDto request, CancellationToken ct)
    {
        if (request.Quantity < 0 || request.Quantity > Core.Constants.Basket.MaxLineItemQuantity)
        {
            var invalidQuantityCtx = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                request.Quantity < 0
                    ? "Quantity cannot be negative."
                    : $"Quantity cannot exceed {Core.Constants.Basket.MaxLineItemQuantity}.",
                null,
                await GetStoreCurrencySymbolAsync(ct),
                invalidQuantityCtx));
        }

        if (await IsActiveBasketDraftLockedAsync(ct))
        {
            var lockedCtx = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                "Quantities on a quoted draft order cannot be modified.",
                null,
                await GetStoreCurrencySymbolAsync(ct),
                lockedCtx));
        }

        await checkoutService.UpdateLineItemQuantity(request.LineItemId, request.Quantity, null, ct);

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket != null && pendingDiscountCodeService != null && basket.Errors.Count == 0)
        {
            var location = await storefrontContext.GetShippingLocationAsync(ct);
            var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : location?.CountryCode;
            var discountedBasket = await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                basket,
                countryCode,
                ct);
            if (discountedBasket != null)
            {
                basket = discountedBasket;
            }
        }

        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var storeCurrencySymbol = await GetStoreCurrencySymbolAsync(ct);
        if (basket == null)
        {
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                "This basket is no longer there. It may have been paid already.",
                basket,
                storeCurrencySymbol,
                displayContext));
        }

        var basketError = basket.Errors.FirstOrDefault(e => e.RelatedLineItemId == request.LineItemId)
            ?? basket.Errors.FirstOrDefault();
        if (basketError != null)
        {
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                string.IsNullOrWhiteSpace(basketError.Message) ? "Failed to update quantity" : basketError.Message,
                basket,
                storeCurrencySymbol,
                displayContext));
        }

        var updateDto = storefrontDtoMapper.MapBasketOperationResult(
            true,
            "Quantity updated",
            basket,
            storeCurrencySymbol,
            displayContext);
        if (HttpContext?.Items["merchello:LastBasketWarnings"] is List<string> updateWarnings && updateWarnings.Count > 0)
        {
            updateDto.Warnings = updateWarnings;
        }
        updateDto.PendingDiscountCode = PeekPendingDiscountCode();
        return Ok(updateDto);
    }

    /// <summary>
    /// Remove item from basket
    /// </summary>
    [HttpDelete("basket/{lineItemId:guid}")]
    public async Task<IActionResult> RemoveItem(Guid lineItemId, CancellationToken ct)
    {
        if (await IsActiveBasketDraftLockedAsync(ct))
        {
            var lockedCtx = await storefrontContext.GetDisplayContextAsync(ct);
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                "Items on a quoted draft order cannot be removed.",
                null,
                await GetStoreCurrencySymbolAsync(ct),
                lockedCtx));
        }

        await checkoutService.RemoveLineItem(lineItemId, null, ct);

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var storeCurrencySymbol = await GetStoreCurrencySymbolAsync(ct);
        var basketError = basket?.Errors.FirstOrDefault(e => e.RelatedLineItemId == lineItemId)
            ?? basket?.Errors.FirstOrDefault(e => !e.IsShippingError);
        if (basketError != null)
        {
            return BadRequest(storefrontDtoMapper.MapBasketOperationResult(
                false,
                string.IsNullOrWhiteSpace(basketError.Message) ? "Failed to remove item from basket" : basketError.Message,
                basket,
                storeCurrencySymbol,
                displayContext));
        }

        var removeDto = storefrontDtoMapper.MapBasketOperationResult(
            true,
            "Item removed",
            basket,
            storeCurrencySymbol,
            displayContext);
        if (HttpContext?.Items["merchello:LastBasketWarnings"] is List<string> removeWarnings && removeWarnings.Count > 0)
        {
            removeDto.Warnings = removeWarnings;
        }
        removeDto.PendingDiscountCode = PeekPendingDiscountCode();
        return Ok(removeDto);
    }

    /// <summary>
    /// Clear the current basket (headless convenience endpoint).
    /// </summary>
    [HttpPost("basket/clear")]
    public async Task<IActionResult> ClearBasket(CancellationToken ct)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, _storeSettingsService, corsPolicyProvider, ct) is { } csrfError)
        {
            return csrfError;
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket != null)
        {
            await checkoutService.DeleteBasket(basket.Id, ct);
        }

        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var clearDto = storefrontDtoMapper.MapBasketOperationResult(
            true,
            "Basket cleared",
            null,
            await GetStoreCurrencySymbolAsync(ct),
            displayContext);
        clearDto.PendingDiscountCode = PeekPendingDiscountCode();
        return Ok(clearDto);
    }


    #region Shipping Country Endpoints

    /// <summary>
    /// Get available shipping countries and current selection
    /// </summary>
    [HttpGet("shipping/countries")]
    public async Task<IActionResult> GetShippingCountries(CancellationToken ct)
    {
        var countries = await locationsService.GetAvailableCountriesAsync(
            new GetAvailableCountriesParameters(),
            ct);
        var current = await storefrontContext.GetShippingLocationAsync(ct);
        var currency = await storefrontContext.GetCurrencyAsync(ct);

        return Ok(storefrontDtoMapper.MapShippingCountries(countries, current, currency));
    }

    /// <summary>
    /// Headless bootstrap endpoint returning location, currency, and basket summary in one call.
    /// </summary>
    [HttpGet("context")]
    public async Task<IActionResult> GetContext(CancellationToken ct)
    {
        var location = await storefrontContext.GetShippingLocationAsync(ct);
        var currency = await storefrontContext.GetCurrencyAsync(ct);
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var currentMember = memberManager != null
            ? await memberManager.GetCurrentMemberAsync()
            : null;

        var dto = storefrontDtoMapper.MapStorefrontContext(
            location,
            currency,
            basket,
            await GetStoreCurrencySymbolAsync(ct),
            displayContext,
            isLoggedIn: currentMember != null,
            memberEmail: currentMember?.Email);

        dto.Culture = !string.IsNullOrWhiteSpace(basket?.Culture)
            ? basket.Culture
            : CultureInfo.CurrentUICulture.Name;
        if (marketService != null)
        {
            var resolvedMarket = await marketService.ResolveMarketForCountryAsync(location.CountryCode, ct);
            dto.MarketId = basket?.MarketId ?? resolvedMarket?.Id;
        }

        if (storeContext != null)
        {
            var activeStore = multiStoreService != null && storeContext.CurrentStoreId != Guid.Empty
                ? await multiStoreService.GetStoreByIdAsync(storeContext.CurrentStoreId, ct)
                : (multiStoreService != null ? await multiStoreService.GetDefaultStoreAsync(ct) : null);

            var runtime = _storeSettingsService != null
                ? await _storeSettingsService.GetRuntimeSettingsAsync(ct)
                : null;
            var storeCurrencyCode = runtime?.Merchello.StoreCurrencyCode
                ?? activeStore?.StoreCurrencyCode
                ?? _settings.StoreCurrencyCode;
            var storeCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;
            var pathPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);

            dto.Store = new StorefrontStoreDto
            {
                Id = activeStore?.Id ?? storeContext.CurrentStoreId,
                StoreKey = activeStore?.StoreKey ?? storeContext.CurrentStoreKey,
                DisplayName = !string.IsNullOrWhiteSpace(activeStore?.DisplayName)
                    ? activeStore.DisplayName
                    : (!string.IsNullOrWhiteSpace(runtime?.Merchello.Store.Name)
                        ? runtime.Merchello.Store.Name
                        : (activeStore?.StoreKey ?? storeContext.CurrentStoreKey)),
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol,
                PathPrefix = string.IsNullOrEmpty(pathPrefix) ? null : pathPrefix
            };
        }

        dto.PendingDiscountCode = PeekPendingDiscountCode(
            basket?.LineItems
                .Where(li => li.LineItemType == Core.Accounting.Models.LineItemType.Discount &&
                             li.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.DiscountCode, out _))
                .Select(li => li.ExtendedData[Core.Constants.ExtendedDataKeys.DiscountCode].UnwrapJsonElement()?.ToString()));
        return Ok(dto);
    }

    /// <summary>
    /// Returns localized storefront checkout, account portal, and mini-cart UI string bundles (P4.3).
    /// </summary>
    [HttpGet("localization")]
    public async Task<IActionResult> GetLocalization([FromQuery] string? culture = null, CancellationToken ct = default)
    {
        var effectiveCulture = !string.IsNullOrWhiteSpace(culture)
            ? culture.Trim()
            : (!string.IsNullOrWhiteSpace(Request.Headers.AcceptLanguage.FirstOrDefault())
                ? Request.Headers.AcceptLanguage.FirstOrDefault()!.Split(',')[0].Split(';')[0].Trim()
                : CultureInfo.CurrentUICulture.Name);

        var strings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(effectiveCulture, ct)
            : new Dictionary<string, string>();
        var isRtl = checkoutLocalizationService?.IsRightToLeft(effectiveCulture) ?? false;

        return Ok(new
        {
            culture = string.IsNullOrWhiteSpace(effectiveCulture) ? "en" : effectiveCulture,
            direction = isRtl ? "rtl" : "ltr",
            isRtl,
            strings
        });
    }

    /// <summary>
    /// Get current shipping country preference
    /// </summary>
    [HttpGet("shipping/country")]
    public async Task<IActionResult> GetCurrentCountry(CancellationToken ct)
    {
        var location = await storefrontContext.GetShippingLocationAsync(ct);

        return Ok(new CountryDto
        {
            Code = location.CountryCode,
            Name = location.CountryName
        });
    }

    /// <summary>
    /// Set shipping country preference. Also updates currency automatically and converts basket amounts.
    /// </summary>
    [HttpPost("shipping/country")]
    public async Task<IActionResult> SetCurrentCountry([FromBody] SetCountryDto request, CancellationToken ct)
    {
        if (await IsActiveBasketDraftLockedAsync(ct))
        {
            return BadRequest(new { message = "Shipping country and currency cannot be changed on a quoted draft order." });
        }

        // Validate the country code
        var countries = await locationsService.GetAvailableCountriesAsync(
            new GetAvailableCountriesParameters(),
            ct);
        var country = countries.FirstOrDefault(c =>
            c.Code.Equals(request.CountryCode, StringComparison.OrdinalIgnoreCase));

        if (country == null)
        {
            return BadRequest(new { message = "Invalid country code" });
        }

        var normalizedRegionCode = string.IsNullOrWhiteSpace(request.RegionCode)
            ? null
            : request.RegionCode.Trim().ToUpperInvariant();
        if (normalizedRegionCode != null)
        {
            var availableRegions = await locationsService.GetAvailableRegionsAsync(
                new GetAvailableRegionsParameters { CountryCode = country.Code },
                ct);
            var matchedRegion = availableRegions.FirstOrDefault(r =>
                r.RegionCode.Equals(normalizedRegionCode, StringComparison.OrdinalIgnoreCase));
            if (matchedRegion == null)
            {
                return BadRequest(new { message = "Invalid or unavailable region code" });
            }

            normalizedRegionCode = matchedRegion.RegionCode;
        }

        // Resolve target currency BEFORE writing cookies (honoring Market.CurrencyCode first,
        // then country-to-currency mapping with supported-currency and FX validation).
        var currency = await storefrontContext.ResolveCurrencyForCountryAsync(country.Code, ct);
        if (currency == null)
        {
            var fallbackContext = await storefrontContext.GetCurrencyContextAsync(ct);
            currency = fallbackContext != null
                ? new StorefrontCurrency(fallbackContext.CurrencyCode, fallbackContext.CurrencySymbol, fallbackContext.DecimalPlaces)
                : await storefrontContext.GetCurrencyAsync(ct);
        }

        // Convert basket to new currency BEFORE emitting Set-Cookie headers so a rejected/failed
        // conversion never leaves browser cookies out of sync with the basket.
        var conversionResult = await checkoutService.ConvertBasketCurrencyAsync(
            new ConvertBasketCurrencyParameters { NewCurrencyCode = currency.CurrencyCode },
            ct);

        if (!conversionResult.Success)
        {
            return BadRequest(new { message = conversionResult.Messages.FirstOrDefault()?.Message ?? "Currency change failed" });
        }

        // Commit shipping country and validated currency cookies now that basket conversion succeeded
        storefrontContext.SetShippingCountry(country.Code, normalizedRegionCode, currency.CurrencyCode);

        // Refresh shipping country/region, Market pricing, tax basis, and totals even when currency is unchanged (e.g. FR -> DE)
        var activeBasket = conversionResult.ResultObject ?? await checkoutService.GetBasket(new GetBasketParameters(), ct);
        // (the country and currency of an agent's checkout are not the visitor's choice).
        if (activeBasket != null && !AgentBasket.IsAgentBasket(activeBasket))
        {
            // Prune any session gift cards denominated in a different currency so checkout state stays clean
            if (checkoutSessionService != null)
            {
                var session = await checkoutSessionService.GetSessionAsync(activeBasket.Id, ct);
                var matchingCards = session.AppliedGiftCards
                    .Where(g => string.Equals(g.CurrencyCode, currency.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matchingCards.Count != session.AppliedGiftCards.Count)
                {
                    await checkoutSessionService.SaveAppliedGiftCardsAsync(activeBasket.Id, matchingCards, ct);
                }
            }
            var normalizedCountry = request.CountryCode.Trim().ToUpperInvariant();
            var normalizedRegion = normalizedRegionCode;

            // RefreshBasketMarketPricingAsync sets the country: it compares it with the old one to reprice frozen lines
            activeBasket.ShippingAddress ??= new Address();
            activeBasket.ShippingAddress.CountyState ??= new CountyState();
            activeBasket.ShippingAddress.CountyState.RegionCode = normalizedRegion;
            activeBasket.CurrencySymbol = currency.CurrencySymbol;

            await checkoutService.RefreshBasketMarketPricingAsync(
                activeBasket,
                normalizedCountry,
                currency.CurrencyCode,
                ct);

            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = activeBasket,
                CountryCode = normalizedCountry,
                RegionCode = normalizedRegion
            }, ct);

            await checkoutDiscountService.RefreshPromotionalDiscountsAsync(
                activeBasket,
                normalizedCountry,
                ct);

            try
            {
                await checkoutService.SaveBasketAsync(new SaveBasketParameters
                {
                    Basket = activeBasket
                }, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                if (await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = activeBasket.Id }, ct) != null)
                {
                    throw;
                }

                // Paid meanwhile. The country is chosen, there is only no basket for it any more.
                return Ok(storefrontDtoMapper.MapSetCountryResult(country, currency));
            }

            // Retry any pending shareable discount link now that the shopper's shipping country/market is updated.
            if (pendingDiscountCodeService != null)
            {
                await pendingDiscountCodeService.TryApplyPendingCodeToBasketAsync(
                    activeBasket,
                    normalizedCountry,
                    ct);
            }
        }

        return Ok(storefrontDtoMapper.MapSetCountryResult(country, currency));
    }

    /// <summary>
    /// Get current storefront currency
    /// </summary>
    [HttpGet("currency")]
    public async Task<IActionResult> GetCurrency(CancellationToken ct)
    {
        var currency = await storefrontContext.GetCurrencyAsync(ct);
        return Ok(storefrontDtoMapper.MapCurrency(currency));
    }

    /// <summary>
    /// Override storefront currency. If basket has items, converts all amounts to the new currency.
    /// </summary>
    [HttpPost("currency")]
    public async Task<IActionResult> SetCurrency([FromBody] SetCurrencyDto request, CancellationToken ct)
    {
        if (await IsActiveBasketDraftLockedAsync(ct))
        {
            return BadRequest(new { message = "Currency cannot be changed on a quoted draft order." });
        }

        var normalizedCurrencyCode = request.CurrencyCode?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(normalizedCurrencyCode) ||
            normalizedCurrencyCode.Length != 3 ||
            !normalizedCurrencyCode.All(char.IsAsciiLetter))
        {
            return BadRequest(new { message = "Invalid currency code. Must be a 3-letter ISO currency code." });
        }

        var supportedCurrencies = currencyService.GetSupportedCurrencies();
        if (supportedCurrencies is { Count: > 0 } &&
            !supportedCurrencies.Any(c => string.Equals(c.Code, normalizedCurrencyCode, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest(new { message = $"Unsupported currency code '{normalizedCurrencyCode}'." });
        }

        // Convert basket to new currency (if basket exists and has items)
        var conversionResult = await checkoutService.ConvertBasketCurrencyAsync(
            new ConvertBasketCurrencyParameters { NewCurrencyCode = normalizedCurrencyCode },
            ct);

        if (!conversionResult.Success)
        {
            return BadRequest(new { message = conversionResult.Messages.FirstOrDefault()?.Message ?? "Currency change failed" });
        }

        // Set the currency cookie for future requests
        storefrontContext.SetCurrency(normalizedCurrencyCode);

        // Prune any session gift cards denominated in a different currency so checkout state stays clean
        if (checkoutSessionService != null && conversionResult.ResultObject != null)
        {
            var session = await checkoutSessionService.GetSessionAsync(conversionResult.ResultObject.Id, ct);
            var matchingCards = session.AppliedGiftCards
                .Where(g => string.Equals(g.CurrencyCode, normalizedCurrencyCode, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchingCards.Count != session.AppliedGiftCards.Count)
            {
                await checkoutSessionService.SaveAppliedGiftCardsAsync(conversionResult.ResultObject.Id, matchingCards, ct);
            }
        }

        var currencyInfo = currencyService.GetCurrency(normalizedCurrencyCode);

        return Ok(storefrontDtoMapper.MapCurrency(new StorefrontCurrency(
            currencyInfo.Code,
            currencyInfo.Symbol,
            currencyInfo.DecimalPlaces)));
    }

    /// <summary>
    /// Get regions for a country
    /// </summary>
    [HttpGet("shipping/countries/{countryCode}/regions")]
    public async Task<IActionResult> GetRegions(string countryCode, CancellationToken ct)
    {
        if (rateLimiter != null)
        {
            var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            var rateLimitResult = rateLimiter.TryAcquire(
                $"storefront-regions-ip:{clientIp}",
                120,
                TimeSpan.FromMinutes(1));
            if (!rateLimitResult.IsAllowed)
            {
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { message = "Too many requests. Please try again later." });
            }
        }

        var normalizedCountry = countryCode?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(normalizedCountry) ||
            normalizedCountry.Length != 2 ||
            !char.IsAsciiLetter(normalizedCountry[0]) ||
            !char.IsAsciiLetter(normalizedCountry[1]))
        {
            return BadRequest(new { message = "Country code must be a valid 2-letter ISO code." });
        }

        var regions = await locationsService.GetAvailableRegionsAsync(
            new GetAvailableRegionsParameters { CountryCode = normalizedCountry },
            ct);
        return Ok(storefrontDtoMapper.MapRegions(normalizedCountry, regions));
    }

    /// <summary>
    /// Check product availability for a country/region
    /// </summary>
    [HttpGet("products/{productId:guid}/availability")]
    public async Task<IActionResult> GetProductAvailability(
        Guid productId,
        [FromQuery] string? countryCode,
        [FromQuery] string? regionCode,
        [FromQuery] int quantity = 1,
        CancellationToken ct = default)
    {
        var product = await productService.GetProduct(new GetProductParameters
        {
            ProductId = productId,
            IncludeProductRoot = true,
            IncludeProductWarehouses = true,
            IncludeProductRootWarehouses = true,
            IncludeShippingRestrictions = true,
            NoTracking = true
        }, ct);

        if (product?.ProductRoot == null ||
            !product.ProductRoot.IsCurrentlyPublished() ||
            !product.AvailableForPurchase ||
            !product.CanPurchase)
        {
            return NotFound(new { message = "Product not found" });
        }

        if (storeContext is { CurrentStoreId: var activeStoreId } && activeStoreId != Guid.Empty)
        {
            if (multiStoreService == null)
            {
                return NotFound(new { message = "Product not found" });
            }

            var allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(activeStoreId, ct);
            if (allowedProductIds != null && !allowedProductIds.Contains(product.ProductRootId))
            {
                return NotFound(new { message = "Product not found" });
            }
        }

        var availability = string.IsNullOrWhiteSpace(countryCode)
            ? await storefrontContext.GetProductAvailabilityAsync(product, quantity, ct)
            : await storefrontContext.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
            {
                Product = product,
                CountryCode = countryCode,
                RegionCode = regionCode,
                Quantity = quantity
            }, ct);

        return Ok(storefrontDtoMapper.MapProductAvailability(availability));
    }

    /// <summary>
    /// Check availability for all basket items
    /// </summary>
    [HttpGet("basket/availability")]
    public async Task<IActionResult> GetBasketAvailability(
        [FromQuery] string? countryCode,
        [FromQuery] string? regionCode,
        CancellationToken ct = default)
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(countryCode, regionCode, ct);

        return Ok(storefrontDtoMapper.MapBasketAvailability(availability));
    }

    /// <summary>
    /// Get estimated shipping cost for the basket based on country/region.
    /// Auto-selects the cheapest shipping option per warehouse group.
    /// </summary>
    [HttpGet("basket/estimated-shipping")]
    public async Task<IActionResult> GetEstimatedShipping(
        [FromQuery] string? countryCode,
        [FromQuery] string? regionCode,
        CancellationToken ct = default)
    {
        // Use current storefront location if not specified
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            var location = await storefrontContext.GetShippingLocationAsync(ct);
            countryCode = location.CountryCode;
            regionCode ??= location.RegionCode;
        }

        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return Ok(storefrontDtoMapper.MapEstimatedShippingFailure("No shipping location available"));
        }

        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (basket == null)
        {
            return Ok(storefrontDtoMapper.MapEstimatedShippingFailure("Basket is empty"));
        }

        // Delegate to service for shipping estimation (business logic now centralized)
        var result = await checkoutService.GetEstimatedShippingAsync(new GetEstimatedShippingParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            RegionCode = regionCode
        }, ct);

        if (!result.Success)
        {
            return Ok(storefrontDtoMapper.MapEstimatedShippingFailure(result.ErrorMessage));
        }

        var displayContext = await storefrontContext.GetDisplayContextForLocationAsync(countryCode, regionCode, ct)
            ?? await storefrontContext.GetDisplayContextAsync(ct);
        return Ok(storefrontDtoMapper.MapEstimatedShippingSuccess(
            result,
            basket,
            displayContext,
            await GetStoreCurrencySymbolAsync(ct)));
    }

    /// <summary>
    /// Uploads a customer personalization file (e.g. artwork for engraving/printing) into opaque non-executable storage (P5.3).
    /// Returns an opaque file token to pass in <c>CustomProperties</c> when adding to basket.
    /// </summary>
    [HttpPost("custom-uploads")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("downloads")]
    [RequestSizeLimit(26_214_400)]
    [RequestFormLimits(MultipartBodyLengthLimit = 26_214_400)]
    [ProducesResponseType<Merchello.Core.Checkout.Models.CustomFileUploadResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> UploadCustomLineItemFile(
        IFormFile file,
        [FromQuery] Guid? productId = null,
        [FromQuery] Guid? optionId = null,
        CancellationToken ct = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, _storeSettingsService, corsPolicyProvider, ct) is { } csrfError)
        {
            return csrfError;
        }

        if (customLineItemFileService == null)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CustomFileUploadResult.Failed("Custom file upload service is not registered."));
        }

        if (rateLimiter != null)
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var minLimit = rateLimiter.TryAcquire($"custom-upload:min:{ip}", 10, TimeSpan.FromMinutes(1));
            var hourLimit = rateLimiter.TryAcquire($"custom-upload:hr:{ip}", 50, TimeSpan.FromHours(1));
            if (!minLimit.IsAllowed || !hourLimit.IsAllowed)
            {
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    CustomFileUploadResult.Failed("Upload rate limit exceeded. Please try again later."));
            }
        }

        if (file == null || file.Length == 0)
        {
            return BadRequest(CustomFileUploadResult.Failed("A non-empty file is required."));
        }

        if (!productId.HasValue || productId.Value == Guid.Empty)
        {
            return BadRequest(CustomFileUploadResult.Failed("A valid productId with an active file-upload option is required."));
        }

        var product = await productService.GetProduct(new GetProductParameters
        {
            ProductId = productId.Value,
            IncludeProductRoot = true,
            NoTracking = true
        }, ct);

        var isAvailableForUpload = product?.ProductRoot != null
            && product.ProductRoot.IsCurrentlyPublished()
            && product.AvailableForPurchase
            && product.CanPurchase;

        if (isAvailableForUpload &&
            storeContext != null &&
            storeContext.CurrentStoreId != Guid.Empty &&
            multiStoreService != null)
        {
            var allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
            if (allowedProductIds != null && !allowedProductIds.Contains(product!.ProductRootId))
            {
                isAvailableForUpload = false;
            }
        }

        if (!isAvailableForUpload)
        {
            return BadRequest(CustomFileUploadResult.Failed("Product is not available for file uploads."));
        }

        var matchingOption = product!.ProductRoot!.ProductOptions?
            .FirstOrDefault(o =>
                !o.IsVariant &&
                o.InputType == Core.Products.Models.OptionInputType.FileUpload &&
                (!optionId.HasValue || o.Id == optionId.Value));

        if (matchingOption == null)
        {
            return BadRequest(CustomFileUploadResult.Failed("Product is not available for file uploads."));
        }

        IReadOnlyList<string>? allowedExtensions = matchingOption.AllowedFileExtensions is { Count: > 0 }
            ? matchingOption.AllowedFileExtensions
            : null;
        long? maxFileSizeBytes = matchingOption.MaxFileSizeBytes;

        await using var stream = file.OpenReadStream();
        var result = await customLineItemFileService.SaveUploadAsync(
            stream,
            file.FileName,
            allowedExtensions: allowedExtensions,
            maxFileSizeBytes: maxFileSizeBytes,
            ct);

        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
    }

    #endregion
}
