using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Models;
using Umbraco.Extensions;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Web;
using System.Threading;
using Umbraco.Cms.Web.Common.Controllers;

namespace Merchello.Controllers;

/// <summary>
/// Renders checkout pages using logical Checkout/* view names so host overrides in ~/Views/Checkout/
/// take priority over the built-in Merchello RCL views.
/// Automatically invoked via Umbraco's route hijacking when ContentType.Alias = "MerchelloCheckout".
/// </summary>
public class MerchelloCheckoutController(
    ILogger<MerchelloCheckoutController> logger,
    ICompositeViewEngine compositeViewEngine,
    IUmbracoContextAccessor umbracoContextAccessor,
    IOptions<CheckoutSettings> checkoutSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    IStorefrontContextService storefrontContext,
    IDiscountService discountService,
    IAddressLookupService addressLookupService,
    ICurrencyService currencyService,
    IMemberManager memberManager,
    ICheckoutPaymentsOrchestrationService checkoutPaymentsService,
    ICheckoutDtoMapper checkoutDtoMapper,
    IAbandonedCheckoutService? abandonedCheckoutService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IRateLimiter? rateLimiter = null,
    ICheckoutStateService? checkoutStateService = null,
    IUpsellEngine? upsellEngine = null)
    : RenderController(logger, compositeViewEngine, umbracoContextAccessor)
{
    private readonly CheckoutSettings _settings = checkoutSettings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <summary>
    /// Renders the checkout view for the current step.
    /// </summary>
    [NonAction]
    public sealed override IActionResult Index()
        => throw new NotImplementedException("Use the async Index overload.");

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var runtimeSettings = await GetRuntimeSettingsAsync(ct);
        var checkoutSettings = runtimeSettings.Checkout;
        var merchelloSettings = runtimeSettings.Merchello;

        if (CurrentPage is not MerchelloCheckoutPage checkoutPage)
        {
            logger.LogWarning("CurrentPage is not a MerchelloCheckoutPage");
            return NotFound();
        }

        if (TryGetRecoveryTokenFromPath(out var recoveryToken))
        {
            return await HandleRecoveryLinkAsync(recoveryToken, ct);
        }

        // Handle confirmation step - load confirmation data once and reuse
        if (checkoutPage.Step == CheckoutStep.Confirmation && checkoutPage.InvoiceId.HasValue)
        {
            // Prevent browser caching of confirmation page (security: prevents shared computer users from seeing previous orders)
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";

            // Security: Verify the Data Protection-signed, time-bound confirmation token cookie
            var confirmationToken = Request.Cookies[Core.Constants.Cookies.ConfirmationToken];
            if (dataProtectionProvider == null ||
                !ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, confirmationToken, checkoutPage.InvoiceId.Value))
            {
                logger.LogWarning(
                    "Unauthorized confirmation access attempt for invoice {InvoiceId}. TokenState={TokenState}",
                    checkoutPage.InvoiceId.Value,
                    string.IsNullOrEmpty(confirmationToken) ? "missing" : "invalid");

                // Show "order not found" instead of revealing whether the invoice exists
                var unauthorizedViewModel = new CheckoutViewModel(
                    checkoutPage.Step,
                    checkoutSettings,
                    merchelloSettings.Store,
                    basket: null,
                    session: null,
                    billingCountries: null,
                    shippingCountries: null,
                    shippingGroups: null,
                    confirmation: null);

                return View("Checkout/Confirmation", unauthorizedViewModel);
            }

            var confirmation = await checkoutService.GetOrderConfirmationAsync(checkoutPage.InvoiceId.Value, ct);

            // Clear basket cookie and per-request cache after successful order
            // This must happen BEFORE any redirect to ensure basket is cleared
            if (confirmation != null)
            {
                Response.Cookies.Delete(
                    Core.Constants.Cookies.BasketId,
                    StorefrontCookieHelper.BuildDeleteOptions(
                        merchelloSettings.Cookies,
                        HttpContext,
                        httpOnly: true));
                HttpContext.Items.Remove("merchello:Basket");
            }

            // Check if we should redirect to custom confirmation URL
            if (confirmation != null && !string.IsNullOrWhiteSpace(checkoutSettings.ConfirmationRedirectUrl))
            {
                var encodedNumber = Uri.EscapeDataString((string)confirmation.InvoiceNumber);
                var redirectUrl = checkoutSettings.ConfirmationRedirectUrl + "?invoiceId=" + confirmation.InvoiceId + "&invoiceNumber=" + encodedNumber;
                return Redirect(redirectUrl);
            }

            var confirmationDecimalPlaces = 2;
            if (confirmation != null)
            {
                var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
                confirmationDecimalPlaces = checkoutDtoMapper.EnrichOrderConfirmationDisplay(
                    confirmation,
                    displayContext,
                    merchelloSettings.StoreCurrencyCode);
            }

            // Pre-serialize line items for analytics (avoid JSON in view)
            string? lineItemsJson = null;
            if (confirmation?.LineItems != null)
            {
                lineItemsJson = System.Text.Json.JsonSerializer.Serialize(
                    confirmation.LineItems
                    .Where(li => li.LineItemType is not Merchello.Core.Accounting.Models.LineItemType.Discount)
                    .Select(li => new
                    {
                        item_id = string.IsNullOrEmpty(li.Sku) ? li.Id.ToString() : li.Sku,
                        item_name = li.Name,
                        price = li.DisplayUnitPrice,
                        quantity = li.Quantity
                    }));
            }

            List<UpsellSuggestionDto> confirmationUpsells = [];
            if (confirmation != null &&
                !confirmation.IsCancelled &&
                !confirmation.IsRefunded &&
                upsellEngine != null)
            {
                try
                {
                    var rawSuggestions = await upsellEngine.GetSuggestionsForInvoiceLocationAsync(
                        confirmation.InvoiceId,
                        UpsellDisplayLocation.Confirmation,
                        ct);
                    confirmationUpsells = rawSuggestions
                        .Where(s => s.Products.Count > 0 || !string.IsNullOrWhiteSpace(s.Message))
                        .Select(MapUpsellSuggestionToDto)
                        .ToList();
                    confirmation.ConfirmationUpsells = confirmationUpsells;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to load confirmation upsells for invoice {InvoiceId}", confirmation.InvoiceId);
                }
            }

            var confirmationViewModel = new CheckoutViewModel(
                checkoutPage.Step,
                checkoutSettings,
                merchelloSettings.Store,
                basket: null,
                session: null,
                billingCountries: null,
                shippingCountries: null,
                shippingGroups: null,
                confirmation: confirmation)
            {
                LineItemsJson = lineItemsJson,
                CurrencyDecimalPlaces = confirmationDecimalPlaces,
                ConfirmationUpsells = confirmationUpsells
            };

            return View("Checkout/Confirmation", confirmationViewModel);
        }

        // Handle post-purchase upsell step
        if (checkoutPage.Step == CheckoutStep.PostPurchase)
        {
            // Prevent caching of post-purchase page
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";

            var postPurchaseViewModel = new CheckoutViewModel(
                checkoutPage.Step,
                checkoutSettings,
                merchelloSettings.Store);

            if (!checkoutPage.InvoiceId.HasValue)
            {
                return View("Checkout/PostPurchase", postPurchaseViewModel);
            }

            // Security: Verify the Data Protection-signed, time-bound confirmation token cookie
            var confirmationToken = Request.Cookies[Core.Constants.Cookies.ConfirmationToken];
            if (dataProtectionProvider == null ||
                !ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, confirmationToken, checkoutPage.InvoiceId.Value))
            {
                logger.LogWarning(
                    "Unauthorized post-purchase access attempt for invoice {InvoiceId}. TokenState={TokenState}",
                    checkoutPage.InvoiceId.Value,
                    string.IsNullOrEmpty(confirmationToken) ? "missing" : "invalid");

                return View("Checkout/PostPurchase", postPurchaseViewModel);
            }

            ViewData["InvoiceId"] = checkoutPage.InvoiceId.Value;
            ViewData["ConfirmationUrl"] = $"/checkout/confirmation/{checkoutPage.InvoiceId.Value}";

            return View("Checkout/PostPurchase", postPurchaseViewModel);
        }

        // Handle payment return/cancel steps
        if (checkoutPage.Step == CheckoutStep.PaymentReturn)
        {
            return View("Checkout/Return", new CheckoutViewModel(checkoutPage.Step, checkoutSettings, merchelloSettings.Store));
        }

        if (checkoutPage.Step == CheckoutStep.PaymentCancelled)
        {
            return View("Checkout/Cancel", new CheckoutViewModel(checkoutPage.Step, checkoutSettings, merchelloSettings.Store));
        }

        // For all other steps (Information, Shipping, Payment), render single-page checkout
        return await RenderSinglePageCheckoutAsync(runtimeSettings, ct);
    }

    /// <summary>
    /// Renders the single-page checkout view.
    /// </summary>
    private async Task<IActionResult> RenderSinglePageCheckoutAsync(
        MerchelloStoreRuntimeSettings runtimeSettings,
        CancellationToken ct)
    {
        var checkoutSettings = runtimeSettings.Checkout;
        var merchelloSettings = runtimeSettings.Merchello;
        // Load basket
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);

        if (basket == null || basket.LineItems.Count == 0)
        {
            // Redirect to cart or home if no basket
            return Redirect("/");
        }

        // Load checkout session if basket exists
        var session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);

        // Load available countries for billing (all countries) and shipping (restricted by warehouse regions)
        var billingCountriesResult = await checkoutService.GetAllCountriesAsync(
            new GetAvailableBillingCountriesParameters(),
            ct);
        var billingCountries = billingCountriesResult.Select(c => new CountryDto { Code = c.Code, Name = c.Name }).ToList();

        var shippingCountriesResult = await checkoutService.GetAvailableCountriesAsync(
            new GetAvailableShippingCountriesParameters(),
            ct);
        var shippingCountries = shippingCountriesResult.Select(c => new CountryDto { Code = c.Code, Name = c.Name }).ToList();

        // Determine default country and matching state/region together to prevent cross-country state mismatches
        // and preserve saved/recovered basket shipping countries when no explicit storefront country cookie is set.
        var storefrontLocation = await storefrontContext.GetShippingLocationAsync(ct);
        var hasExplicitStorefrontCookie = Request.Cookies.ContainsKey(Core.Constants.Cookies.ShippingCountry);
        var hasExplicitCurrencyCookie = Request.Cookies.ContainsKey(Core.Constants.Cookies.Currency);

        string defaultCountryCode;
        string? defaultStateCode;
        if (hasExplicitStorefrontCookie && !string.IsNullOrWhiteSpace(storefrontLocation.CountryCode))
        {
            defaultCountryCode = storefrontLocation.CountryCode;
            defaultStateCode = storefrontLocation.RegionCode;
        }
        else if (!string.IsNullOrWhiteSpace(session?.ShippingAddress?.CountryCode))
        {
            defaultCountryCode = session.ShippingAddress.CountryCode;
            defaultStateCode = session.ShippingAddress.CountyState?.RegionCode;
        }
        else if (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode))
        {
            defaultCountryCode = basket.ShippingAddress.CountryCode;
            defaultStateCode = basket.ShippingAddress.CountyState?.RegionCode;
        }
        else
        {
            defaultCountryCode = storefrontLocation.CountryCode
                ?? merchelloSettings.DefaultShippingCountry
                ?? "US";
            defaultStateCode = storefrontLocation.RegionCode;
        }

        // Initialize checkout with default country FIRST (may sync basket.Currency to country)
        InitializeCheckoutResult? initPayload = null;
        if (!string.IsNullOrEmpty(defaultCountryCode))
        {
            var initResult = await checkoutService.InitializeCheckoutAsync(
                new InitializeCheckoutParameters
                {
                    Basket = basket,
                    CountryCode = defaultCountryCode,
                    StateCode = defaultStateCode,
                    AutoSelectShipping = true,
                    Email = session?.BillingAddress.Email
                }, ct);

            if (initResult.Success && initResult.ResultObject != null)
            {
                initPayload = initResult.ResultObject;
                basket = initPayload.Basket;

                // Sync currency cookie if initialization updated basket.Currency and no explicit cookie overrides it
                if (!hasExplicitCurrencyCookie && !string.IsNullOrWhiteSpace(basket.Currency))
                {
                    storefrontContext.SetCurrency(basket.Currency);
                }
            }
        }

        // Get full display context AFTER checkout initialization so currency and tax-inclusive settings are in sync
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayCurrencyCode = displayContext.CurrencyCode;
        var displayCurrencySymbol = displayContext.CurrencySymbol;
        var exchangeRate = displayContext.ExchangeRate;

        List<ShippingGroupDto>? shippingGroups = null;
        if (initPayload != null)
        {
            shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
                initPayload.GroupingResult,
                initPayload.AutoSelectedShippingOptions,
                displayContext,
                basket.EffectiveShippingTaxRate,
                session?.SelectedDeliveryDates);
        }

        // Reload session after initialization (may have been updated)
        session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);

        // Check if there are any active discount codes to show the discount input
        var showDiscountCode = await discountService.HasActiveCodeDiscountsAsync(ct);

        // Check if the current user is logged in as a member
        var currentMember = await memberManager.GetCurrentMemberAsync();
        var isLoggedIn = currentMember != null;

        // Clean stale basket email for authenticated members
        if (isLoggedIn
            && !string.IsNullOrWhiteSpace(currentMember!.Email)
            && basket.BillingAddress != null
            && !string.Equals(basket.BillingAddress.Email, currentMember.Email, StringComparison.OrdinalIgnoreCase))
        {
            basket.BillingAddress.Email = currentMember.Email;
            await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        }

        // Check if basket contains digital products (requires account creation)
        var hasDigitalProducts = await checkoutService.BasketHasDigitalProductsAsync(
            new BasketHasDigitalProductsParameters { Basket = basket },
            ct);

        var addressLookupConfig = await addressLookupService.GetClientConfigAsync(null, ct);

        // Build express config server-side to avoid redundant API call - client falls back if this fails
        var expressConfig = await BuildExpressConfigSafeAsync(basket, ct);

        // Build canonical CheckoutStateDto snapshot for instant frontend hydration
        CheckoutStateDto? initialState = null;
        if (checkoutStateService != null)
        {
            try
            {
                initialState = await checkoutStateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
                {
                    CountryCode = defaultCountryCode,
                    RegionCode = defaultStateCode,
                    IncludePaymentOptions = true,
                    IncludeUpsells = true
                }, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to build canonical CheckoutStateDto during page render; falling back to minimal initial state");
            }
        }

        // Use basket's effective shipping tax rate when context rate is null (proportional mode)
        var effectiveDisplayContext = displayContext.ShippingTaxRate.HasValue
            ? displayContext
            : displayContext with { ShippingTaxRate = basket.EffectiveShippingTaxRate };

        // Calculate display amounts using centralized method (includes tax-inclusive calculations and GROSS reconciliation)
        var displayAmounts = basket.GetDisplayAmounts(effectiveDisplayContext, currencyService);

        var viewModel = new CheckoutViewModel(
            CheckoutStep.Information,
            checkoutSettings,
            merchelloSettings.Store,
            basket,
            session,
            billingCountries,
            shippingCountries,
            shippingGroups)
        {
            DefaultCountryCode = defaultCountryCode,
            DefaultStateCode = defaultStateCode,
            IsSinglePageCheckout = true,
            DisplayCurrencyCode = displayCurrencyCode,
            DisplayCurrencySymbol = displayCurrencySymbol,
            ExchangeRate = exchangeRate,
            CurrencyDecimalPlaces = displayContext.DecimalPlaces,
            ShowDiscountCode = showDiscountCode,
            IsLoggedIn = isLoggedIn,
            MemberEmail = currentMember?.Email,
            HasDigitalProducts = hasDigitalProducts,
            IsSimpleMode = runtimeSettings.IsSimpleMode,
            IsDigitalOnly = initialState?.IsDigitalOnly ?? false,
            InitialState = initialState,
            DisplayTotal = displayAmounts.Total,
            DisplaySubTotal = displayAmounts.SubTotal,
            DisplayShipping = displayAmounts.Shipping,
            DisplayTax = displayAmounts.Tax,
            DisplayDiscount = displayAmounts.Discount,
            // Tax-inclusive display properties (use reconciled values from DisplayAmounts)
            DisplayPricesIncTax = displayAmounts.DisplayPricesIncTax,
            TaxInclusiveDisplaySubTotal = displayAmounts.TaxInclusiveSubTotal,
            FormattedTaxInclusiveDisplaySubTotal = currencyService.FormatWithSymbol(displayAmounts.TaxInclusiveSubTotal, displayCurrencySymbol, displayContext.DecimalPlaces),
            TaxInclusiveDisplayDiscount = displayAmounts.TaxInclusiveDiscount,
            TaxIncludedMessage = displayAmounts.TaxIncludedMessage,
            AddressLookup = addressLookupConfig,
            ExpressCheckoutConfig = expressConfig
        };

        return View("Checkout/SinglePage", viewModel);
    }

    private async Task<MerchelloStoreRuntimeSettings> GetRuntimeSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return new MerchelloStoreRuntimeSettings
            {
                Checkout = _settings,
                Merchello = _merchelloSettings
            };
        }

        return await _storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private bool TryGetRecoveryTokenFromPath(out string token)
    {
        token = string.Empty;

        var segments = Request.Path.Value?
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments is not { Length: 3 })
        {
            return false;
        }

        if (!segments[0].Equals("checkout", StringComparison.OrdinalIgnoreCase) ||
            !segments[1].Equals("recover", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(segments[2]))
        {
            return false;
        }

        token = segments[2];
        return true;
    }

    private async Task<IActionResult> HandleRecoveryLinkAsync(string token, CancellationToken ct)
    {
        if (rateLimiter != null)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateLimitResult = rateLimiter.TryAcquire($"cart-recovery:{clientIp}", 10, TimeSpan.FromMinutes(1));
            if (!rateLimitResult.IsAllowed)
            {
                logger.LogWarning("Rate limit exceeded for checkout recovery link from IP {ClientIp}", clientIp);
                return StatusCode(StatusCodes.Status429TooManyRequests);
            }
        }

        if (abandonedCheckoutService == null)
        {
            logger.LogWarning("Abandoned checkout service unavailable for recovery token route.");
            return Redirect("/checkout/information");
        }

        var recoveryResult = await abandonedCheckoutService.RestoreBasketFromRecoveryAsync(token, ct);
        if (recoveryResult.ResultObject == null)
        {
            var message = recoveryResult.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket.";
            logger.LogInformation("Checkout recovery link failed: {Message}", message);
            return Redirect("/checkout/information");
        }

        var basket = recoveryResult.ResultObject;
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        EnsureBasketCookie(basket);
        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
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

        return Redirect("/checkout/information");
    }

    private void EnsureBasketCookie(Basket basket)
    {
        // Always set the basket cookie during recovery so logged-out devices (e.g., mobile)
        // can load a previously logged-in customer's recovered basket.
        Response.Cookies.Append(
            Core.Constants.Cookies.BasketId,
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                _merchelloSettings.Cookies,
                HttpContext,
                expires: DateTimeOffset.UtcNow.AddDays(30),
                httpOnly: true));
    }

    private UpsellSuggestionDto MapUpsellSuggestionToDto(UpsellSuggestion suggestion) => new()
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
            ImageUrl = ResolveFirstUpsellImageUrl(p.Images),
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

    private string? ResolveFirstUpsellImageUrl(List<string> images)
    {
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image)) continue;

            if (image.StartsWith('/') ||
                image.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                image.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return image;
            }

            if (Guid.TryParse(image, out var mediaKey))
            {
                try
                {
                    var media = UmbracoContext.Media?.GetById(mediaKey);
                    var url = media?.Url();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return url;
                    }
                }
                catch (InvalidOperationException)
                {
                    // UmbracoContext not available (e.g., unit tests)
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Builds express config without throwing - returns null on failure so the client can fall back to the API.
    /// </summary>
    private async Task<ExpressCheckoutConfigDto?> BuildExpressConfigSafeAsync(Basket basket, CancellationToken ct)
    {
        try
        {
            return await checkoutPaymentsService.BuildExpressConfigFromBasketAsync(basket, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to build express checkout config during page render; client will fall back to API");
            return null;
        }
    }
}
