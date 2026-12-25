using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Helpers;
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
using Merchello.Routing;
using Umbraco.Extensions;
using Merchello.Filters;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Web;
using System.Globalization;
using System.Threading;
using Merchello.Core.Localization.Services.Interfaces;
using Umbraco.Cms.Web.Common.Controllers;

namespace Merchello.Controllers;

/// <summary>
/// Renders checkout pages using logical Checkout/* view names so host overrides in ~/Views/Checkout/
/// take priority over the built-in Merchello RCL views.
/// Automatically invoked via Umbraco's route hijacking when ContentType.Alias = "MerchelloCheckout".
/// </summary>
[AgentCheckoutContext]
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
    IUpsellEngine? upsellEngine = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null,
    IInvoiceService? invoiceService = null,
    ICheckoutPaymentGuardService? guardService = null,
    ICustomerService? customerService = null,
    IStoreContext? storeContext = null)
    : RenderController(logger, compositeViewEngine, umbracoContextAccessor)
{
    private readonly CheckoutSettings _settings = checkoutSettings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private string? ActiveStoreKey =>
        storeContext != null && !storeContext.IsDefaultStore && !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : null;
    private string EffectiveStoreKeyForViews =>
        !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : Core.Constants.MultiStore.DefaultStoreKey;
    private string StoreHomeUrl => ResolveStoreHomeUrl();
    private string CheckoutBaseUrl => StoreRoutingHelper.BuildCheckoutUrl(HttpContext);

    private string ResolveCheckoutViewName(string logicalViewName)
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            logicalViewName,
            EffectiveStoreKeyForViews,
            isMainPage: true);
    }

    private string ResolveCheckoutLayoutName()
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            "Checkout/_Layout",
            EffectiveStoreKeyForViews,
            isMainPage: false);
    }

    private string ResolveStoreHomeUrl()
    {
        var prefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        if (string.IsNullOrEmpty(prefix))
        {
            return "/";
        }

        return StoreRoutingHelper.HasUmbracoRootForPrefix(HttpContext, UmbracoContext, prefix)
            ? $"{prefix}/"
            : "/";
    }
    private string BasketCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext);
    private string ConfirmationTokenCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ConfirmationToken, storeContext);
    private string ShippingCountryCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.ShippingCountry, storeContext);
    private string CurrencyCookieName => StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.Currency, storeContext);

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

        if (TryGetRecoveryTokenFromPath(runtimeSettings.AbandonedCheckout, out var recoveryToken))
        {
            return await HandleRecoveryLinkAsync(recoveryToken, runtimeSettings, ct);
        }

        // Handle confirmation step - load confirmation data once and reuse
        if (checkoutPage.Step == CheckoutStep.Confirmation && checkoutPage.InvoiceId.HasValue)
        {
            // Prevent browser caching of confirmation page (security: prevents shared computer users from seeing previous orders)
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";

            var (viewCulture, viewStrings) = await ResolveLocalizationAsync(null, ct);

            // Security: Verify the Data Protection-signed, time-bound confirmation token cookie
            var confirmationToken = Request.Cookies[ConfirmationTokenCookieName];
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
                    confirmation: null)
                {
                    Culture = viewCulture,
                    LocalizedStrings = viewStrings,
                    StoreKey = ActiveStoreKey,
                    StoreHomeUrl = StoreHomeUrl,
                    CheckoutBaseUrl = CheckoutBaseUrl,
                    LayoutViewName = ResolveCheckoutLayoutName()
                };

                return View(ResolveCheckoutViewName("Checkout/Confirmation"), unauthorizedViewModel);
            }

            // Multi-store isolation: verify invoice belongs to active store
            if (invoiceService != null)
            {
                var confirmationInvoice = await invoiceService.GetInvoiceAsync(checkoutPage.InvoiceId.Value, ct);
                if (confirmationInvoice == null ||
                    (guardService != null ? !guardService.IsInvoiceInActiveStore(confirmationInvoice) : confirmationInvoice.StoreId.HasValue))
                {
                    logger.LogWarning(
                        "Cross-store confirmation access blocked for invoice {InvoiceId}.",
                        checkoutPage.InvoiceId.Value);

                    var crossStoreViewModel = new CheckoutViewModel(
                        checkoutPage.Step,
                        checkoutSettings,
                        merchelloSettings.Store,
                        confirmation: null)
                    {
                        Culture = viewCulture,
                        LocalizedStrings = viewStrings,
                        StoreKey = ActiveStoreKey,
                        StoreHomeUrl = StoreHomeUrl,
                        CheckoutBaseUrl = CheckoutBaseUrl,
                        LayoutViewName = ResolveCheckoutLayoutName()
                    };

                    return View(ResolveCheckoutViewName("Checkout/Confirmation"), crossStoreViewModel);
                }
            }

            var confirmation = await checkoutService.GetOrderConfirmationAsync(checkoutPage.InvoiceId.Value, ct);

            // Clear basket cookie and per-request cache after successful order
            // This must happen BEFORE any redirect to ensure basket is cleared
            if (confirmation != null && !await HasOtherBasketAsync(checkoutPage.InvoiceId.Value, ct))
            {
                Response.Cookies.Delete(
                    BasketCookieName,
                    StorefrontCookieHelper.BuildDeleteOptions(
                        merchelloSettings.Cookies,
                        HttpContext,
                        httpOnly: true));
                HttpContext.Items.Remove("merchello:Basket");
            }

            // Check if we should redirect to custom confirmation URL (defense-in-depth: same-origin or configured store host only)
            if (confirmation != null && !string.IsNullOrWhiteSpace(checkoutSettings.ConfirmationRedirectUrl))
            {
                var rawRedirect = checkoutSettings.ConfirmationRedirectUrl.Trim();
                if (IsSafeConfirmationRedirectTarget(rawRedirect, merchelloSettings.Store.WebsiteUrl, Request.Host.Host))
                {
                    var redirectUrl = QueryHelpers.AddQueryString(
                        rawRedirect,
                        new Dictionary<string, string?>
                        {
                            ["invoiceId"] = confirmation.InvoiceId.ToString(),
                            ["invoiceNumber"] = confirmation.InvoiceNumber
                        });
                    return Redirect(redirectUrl);
                }

                logger.LogWarning(
                    "Blocked unsafe off-site ConfirmationRedirectUrl '{RedirectUrl}' on checkout confirmation.",
                    rawRedirect);
            }

            var confirmationDecimalPlaces = 2;
            if (confirmation != null)
            {
                var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
                confirmationDecimalPlaces = checkoutDtoMapper.EnrichOrderConfirmationDisplay(
                    confirmation,
                    displayContext,
                    merchelloSettings.StoreCurrencyCode);
                await checkoutDtoMapper.PopulateLineItemImagesAsync(confirmation.LineItems, ct);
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
                Culture = viewCulture,
                LocalizedStrings = viewStrings,
                LineItemsJson = lineItemsJson,
                CurrencyDecimalPlaces = confirmationDecimalPlaces,
                ConfirmationUpsells = confirmationUpsells,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            };

            return View(ResolveCheckoutViewName("Checkout/Confirmation"), confirmationViewModel);
        }

        // Handle post-purchase upsell step
        if (checkoutPage.Step == CheckoutStep.PostPurchase)
        {
            // Prevent caching of post-purchase page
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";

            var (ppCulture, ppStrings) = await ResolveLocalizationAsync(null, ct);
            var postPurchaseViewModel = new CheckoutViewModel(
                checkoutPage.Step,
                checkoutSettings,
                merchelloSettings.Store)
            {
                Culture = ppCulture,
                LocalizedStrings = ppStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            };

            if (!checkoutPage.InvoiceId.HasValue)
            {
                return View(ResolveCheckoutViewName("Checkout/PostPurchase"), postPurchaseViewModel);
            }

            // Security: Verify the Data Protection-signed, time-bound confirmation token cookie
            var confirmationToken = Request.Cookies[ConfirmationTokenCookieName];
            if (dataProtectionProvider == null ||
                !ConfirmationTokenHelper.TryValidateToken(dataProtectionProvider, confirmationToken, checkoutPage.InvoiceId.Value))
            {
                logger.LogWarning(
                    "Unauthorized post-purchase access attempt for invoice {InvoiceId}. TokenState={TokenState}",
                    checkoutPage.InvoiceId.Value,
                    string.IsNullOrEmpty(confirmationToken) ? "missing" : "invalid");

                return View(ResolveCheckoutViewName("Checkout/PostPurchase"), postPurchaseViewModel);
            }

            if (invoiceService != null)
            {
                var ppInvoice = await invoiceService.GetInvoiceAsync(checkoutPage.InvoiceId.Value, ct);
                if (ppInvoice == null ||
                    (guardService != null ? !guardService.IsInvoiceInActiveStore(ppInvoice) : ppInvoice.StoreId.HasValue))
                {
                    logger.LogWarning(
                        "Cross-store post-purchase access blocked for invoice {InvoiceId}.",
                        checkoutPage.InvoiceId.Value);
                    return View(ResolveCheckoutViewName("Checkout/PostPurchase"), postPurchaseViewModel);
                }
            }

            ViewData["InvoiceId"] = checkoutPage.InvoiceId.Value;
            ViewData["ConfirmationUrl"] = StoreRoutingHelper.BuildCheckoutUrl(HttpContext, $"confirmation/{checkoutPage.InvoiceId.Value}");

            return View(ResolveCheckoutViewName("Checkout/PostPurchase"), postPurchaseViewModel);
        }

        // Handle payment return/cancel steps
        if (checkoutPage.Step == CheckoutStep.PaymentReturn)
        {
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";
            var (retCulture, retStrings) = await ResolveLocalizationAsync(null, ct);
            return View(ResolveCheckoutViewName("Checkout/Return"), new CheckoutViewModel(checkoutPage.Step, checkoutSettings, merchelloSettings.Store)
            {
                Culture = retCulture,
                LocalizedStrings = retStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
        }

        if (checkoutPage.Step == CheckoutStep.PaymentCancelled)
        {
            Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";

            // Immediately compensate any split-tender gift card debits placed on the cancelled redirect invoice
            Guid? cancelledInvoiceId = Guid.TryParse(Request.Query["invoiceId"].FirstOrDefault(), out var parsedCancelId)
                ? parsedCancelId
                : null;
            try
            {
                await checkoutPaymentsService.HandleCancelAsync(new PaymentReturnQueryDto
                {
                    InvoiceId = cancelledInvoiceId,
                    TransactionId = Request.Query["transactionId"].FirstOrDefault(),
                    Provider = Request.Query["provider"].FirstOrDefault()
                }, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process payment cancellation cleanup for invoice {InvoiceId}", cancelledInvoiceId);
            }

            var (cancelCulture, cancelStrings) = await ResolveLocalizationAsync(null, ct);
            return View(ResolveCheckoutViewName("Checkout/Cancel"), new CheckoutViewModel(checkoutPage.Step, checkoutSettings, merchelloSettings.Store)
            {
                Culture = cancelCulture,
                LocalizedStrings = cancelStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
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
            // Redirect to active store home if no basket
            return Redirect(StoreHomeUrl);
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
        // Showing the checkout of an agent changes nothing about it: whoever has the link may only want to look.
        var isAgentCheckout = AgentBasket.IsAgentBasket(basket);
        var hasExplicitStorefrontCookie = !isAgentCheckout && Request.Cookies.ContainsKey(ShippingCountryCookieName);
        var hasExplicitCurrencyCookie = Request.Cookies.ContainsKey(CurrencyCookieName);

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

        // Check if basket contains digital or subscription products (which still require an account even under GuestOnly)
        var hasDigitalProducts = await checkoutService.BasketHasDigitalProductsAsync(
            new BasketHasDigitalProductsParameters { Basket = basket },
            ct);
        var hasSubscriptionProducts = guardService?.BasketHasSubscriptionProducts(basket) == true
            || BasketHasSubscriptionLineItem(basket);
        var isGuestOnlyCheckout = checkoutSettings.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly
            && !hasDigitalProducts
            && !hasSubscriptionProducts;

        // Check if the current user is logged in as a member BEFORE initializing checkout
        // so logged-in members are tracked for abandoned checkout immediately on /checkout entry.
        // In strict GuestOnly mode (non-digital, non-subscription), decouple checkout from Umbraco Members.
        var currentMember = isGuestOnlyCheckout ? null : await memberManager.GetCurrentMemberAsync();
        var isLoggedIn = currentMember != null;

        // Clean stale basket email for authenticated members before checkout initialization
        if (isLoggedIn
            && !isAgentCheckout
            && !string.IsNullOrWhiteSpace(currentMember!.Email)
            && basket.BillingAddress != null
            && !string.Equals(basket.BillingAddress.Email, currentMember.Email, StringComparison.OrdinalIgnoreCase))
        {
            basket.BillingAddress.Email = currentMember.Email;
            await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        }

        // Initialize checkout with default country FIRST (may sync basket.Currency to country)
        InitializeCheckoutResult? initPayload = null;
        if (!string.IsNullOrEmpty(defaultCountryCode))
        {
            var effectiveEmail = !string.IsNullOrWhiteSpace(currentMember?.Email)
                ? currentMember.Email
                : !string.IsNullOrWhiteSpace(session?.BillingAddress.Email)
                    ? session.BillingAddress.Email
                    : basket.BillingAddress?.Email;

            CrudResult<InitializeCheckoutResult> initResult;
            if (session != null &&
                string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase))
            {
                initResult = await checkoutService.SetFulfillmentModeAsync(
                    new SetFulfillmentModeParameters
                    {
                        Basket = basket,
                        Session = session,
                        FulfillmentMode = "pickup",
                        PickupWarehouseId = session.SelectedPickupWarehouseId,
                        IsPreview = isAgentCheckout
                    }, ct);
            }
            else
            {
                initResult = await checkoutService.InitializeCheckoutAsync(
                    new InitializeCheckoutParameters
                    {
                        Basket = basket,
                        CountryCode = defaultCountryCode,
                        StateCode = defaultStateCode,
                        AutoSelectShipping = true,
                        Email = effectiveEmail,
                        IsEmailOfMember = isLoggedIn,
                        IsPreview = isAgentCheckout,
                        // Reloading or returning to /checkout must keep the shipping methods the customer already
                        // chose; auto-select only fills in shipments that have no valid choice yet.
                        PreviousShippingSelections = session?.SelectedShippingOptions is { Count: > 0 } savedSelections
                            ? savedSelections.ToDictionary(selection => selection.Key.ToString(), selection => selection.Value)
                            : null
                    }, ct);
            }

            if (initResult.ResultObject != null)
            {
                initPayload = initResult.ResultObject;
                if (initResult.Success)
                {
                    basket = initPayload.Basket;

                    // Sync shipping country/region cookie when pickup mode resolved a warehouse in a different jurisdiction
                    var resolvedCountry = basket.ShippingAddress?.CountryCode;
                    var resolvedRegion = basket.ShippingAddress?.CountyState?.RegionCode;
                    if (!string.IsNullOrWhiteSpace(resolvedCountry))
                    {
                        defaultCountryCode = resolvedCountry;
                        defaultStateCode = resolvedRegion;
                        storefrontContext.SetShippingCountry(resolvedCountry, resolvedRegion);
                    }

                    // Sync currency cookie if initialization updated basket.Currency and no explicit cookie overrides it
                    if (!hasExplicitCurrencyCookie && !string.IsNullOrWhiteSpace(basket.Currency))
                    {
                        storefrontContext.SetCurrency(basket.Currency);
                    }
                }
            }
        }

        QuotedBasket.KeepCurrency(basket, storefrontContext);

        // Get full display context AFTER checkout initialization so currency and tax-inclusive settings are in sync
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayCurrencyCode = displayContext.CurrencyCode;
        var displayCurrencySymbol = displayContext.CurrencySymbol;
        var exchangeRate = displayContext.ExchangeRate;

        List<ShippingGroupDto>? shippingGroups = null;
        List<CheckoutShippingOptionDto>? pickupLocations = null;
        if (initPayload != null)
        {
            shippingGroups = checkoutDtoMapper.MapOrderGroupsToDto(
                initPayload.GroupingResult,
                initPayload.AutoSelectedShippingOptions,
                displayContext.ForQuote(basket),
                basket.EffectiveShippingTaxRate,
                session?.SelectedDeliveryDates);
            pickupLocations = checkoutDtoMapper.MapPickupLocationsToDto(
                initPayload.GroupingResult.AvailablePickupLocations,
                displayContext);
        }

        // Reload session after initialization (may have been updated)
        session = await checkoutSessionService.GetSessionAsync(basket.Id, ct);

        // Check if there are any active discount codes to show the discount input
        var showDiscountCode = await discountService.HasActiveCodeDiscountsAsync(ct);

        // Read and clear transient recovery notice cookie (set by HandleRecoveryLinkAsync)
        var (recoveryNotice, recoveryWarnings) = ConsumeRecoveryNoticeCookie(merchelloSettings);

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
                    PrecomputedBasket = basket,
                    CountryCode = defaultCountryCode,
                    RegionCode = defaultStateCode,
                    IncludePaymentOptions = true,
                    IncludeUpsells = true,
                    PrecomputedShippingGroups = shippingGroups,
                    PrecomputedPickupLocations = pickupLocations,
                    PrecomputedExpressConfig = expressConfig,
                    PrecomputedHasDigitalProducts = hasDigitalProducts,
                    PrecomputedHasActiveCodeDiscounts = showDiscountCode,
                    PrecomputedAddressLookupConfig = addressLookupConfig
                }, ct);

                if (initialState != null && (!string.IsNullOrWhiteSpace(recoveryNotice) || recoveryWarnings.Count > 0))
                {
                    initialState.RecoveryNotice = recoveryNotice;
                    initialState.RecoveryWarnings = recoveryWarnings;
                }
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

        var (checkoutCulture, localizedStrings) = await ResolveLocalizationAsync(basket.Culture, ct);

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
            Culture = checkoutCulture,
            LocalizedStrings = localizedStrings,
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
            ExpressCheckoutConfig = expressConfig,
            RecoveryNotice = recoveryNotice,
            RecoveryWarnings = recoveryWarnings,
            StoreKey = ActiveStoreKey,
            StoreHomeUrl = StoreHomeUrl,
            CheckoutBaseUrl = CheckoutBaseUrl,
            LayoutViewName = ResolveCheckoutLayoutName()
        };

        return View(ResolveCheckoutViewName("Checkout/SinglePage"), viewModel);
    }

    private async Task<(string Culture, Dictionary<string, string> Strings)> ResolveLocalizationAsync(
        string? basketCulture,
        CancellationToken ct)
    {
        var culture = !string.IsNullOrWhiteSpace(basketCulture)
            ? basketCulture
            : (!string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
                ? CultureInfo.CurrentUICulture.Name
                : "en");
        var strings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(culture, ct)
            : new Dictionary<string, string>();
        return (culture, strings);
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

    /// <summary>
    /// Whether the cookie names another basket than the one just ordered, for example from a recovery link that the
    /// shopper used while the payment was on its way.
    /// </summary>
    private async Task<bool> HasOtherBasketAsync(Guid invoiceId, CancellationToken ct) =>
        invoiceService != null &&
        Guid.TryParse(Request.Cookies[BasketCookieName], out var cookieBasketId) &&
        await invoiceService.GetInvoiceAsync(invoiceId, ct) is { BasketId: { } orderedBasketId } &&
        orderedBasketId != cookieBasketId;

    private const string RecoveryNoticeCookieName = "merchello_recovery_notice";

    private bool TryGetRecoveryTokenFromPath(AbandonedCheckoutSettings abandonedSettings, out string token)
    {
        token = string.Empty;

        var rawPath = StoreRoutingHelper.StripPathPrefix(
            (Request.Path.Value ?? string.Empty).Trim('/'),
            StoreRoutingHelper.GetStashedPathPrefix(HttpContext));
        var segments = rawPath
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments is not { Length: >= 2 })
        {
            return false;
        }

        // Check configured RecoveryUrlBase first (supports custom relative paths like /cart/recover)
        if (TryMatchRecoveryPrefix(segments, abandonedSettings.RecoveryUrlBase, out token))
        {
            return true;
        }

        // Fallback to standard /checkout/recover/{token} so previously emailed links keep working
        return TryMatchRecoveryPrefix(segments, "/checkout/recover", out token);
    }

    private static bool TryMatchRecoveryPrefix(string[] pathSegments, string? configuredBase, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(configuredBase))
        {
            return false;
        }

        var prefix = configuredBase.Trim();
        if (Uri.TryCreate(prefix, UriKind.Absolute, out var absoluteUri))
        {
            prefix = absoluteUri.AbsolutePath;
        }

        var prefixSegments = prefix
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (prefixSegments.Length == 0 || pathSegments.Length != prefixSegments.Length + 1)
        {
            return false;
        }

        for (var i = 0; i < prefixSegments.Length; i++)
        {
            if (!pathSegments[i].Equals(prefixSegments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var candidate = pathSegments[^1];
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        token = candidate;
        return true;
    }

    private async Task<IActionResult> HandleRecoveryLinkAsync(
        string token,
        MerchelloStoreRuntimeSettings runtimeSettings,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        var checkoutSettings = runtimeSettings.Checkout;
        var merchelloSettings = runtimeSettings.Merchello;
        var (recoveryCulture, recoveryStrings) = await ResolveLocalizationAsync(null, ct);

        string Localize(Dictionary<string, string> strings, string key, string fallback) =>
            strings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

        if (rateLimiter != null)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateLimitResult = rateLimiter.TryAcquire($"cart-recovery:{clientIp}", 20, TimeSpan.FromMinutes(1));
            if (!rateLimitResult.IsAllowed)
            {
                logger.LogWarning("Rate limit exceeded for checkout recovery link from IP {ClientIp}", clientIp);
                Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return View(ResolveCheckoutViewName("Checkout/RecoveryStatus"), new CheckoutRecoveryStatusViewModel(
                    checkoutSettings,
                    merchelloSettings.Store,
                    "rate-limited",
                    Localize(recoveryStrings, "checkout.recoveryRateLimitedHeading", "Too many attempts"),
                    Localize(recoveryStrings, "checkout.recoveryRateLimitedMessage", "Please wait a moment and try opening your recovery link again."))
                {
                    Culture = recoveryCulture,
                    LocalizedStrings = recoveryStrings,
                    StoreKey = ActiveStoreKey,
                    StoreHomeUrl = StoreHomeUrl,
                    CheckoutBaseUrl = CheckoutBaseUrl,
                    LayoutViewName = ResolveCheckoutLayoutName()
                });
            }
        }

        if (abandonedCheckoutService == null)
        {
            logger.LogWarning("Abandoned checkout service unavailable for recovery token route.");
            return View(ResolveCheckoutViewName("Checkout/RecoveryStatus"), new CheckoutRecoveryStatusViewModel(
                checkoutSettings,
                merchelloSettings.Store,
                "invalid",
                Localize(recoveryStrings, "checkout.recoveryUnavailableHeading", "Basket recovery unavailable"),
                Localize(recoveryStrings, "checkout.recoveryUnavailableMessage", "We couldn't restore your basket right now. Please return to the store to continue shopping."))
            {
                Culture = recoveryCulture,
                LocalizedStrings = recoveryStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
        }

        // Validate recovery token read-only BEFORE checking ownership so unauthenticated prefetchers/scanners
        // never overwrite a member's live basket or prematurely mark AbandonedCheckout as Recovered.
        var validationResult = await abandonedCheckoutService.ValidateRecoveryTokenAsync(token, ct);
        if (validationResult?.ResultObject == null)
        {
            var message = validationResult?.Messages.FirstOrDefault()?.Message ?? "Unable to recover basket.";
            logger.LogInformation("Checkout recovery link failed: {Message}", message);

            var (code, heading, customerMessage) = ClassifyRecoveryFailure(message, recoveryStrings);
            return View(ResolveCheckoutViewName("Checkout/RecoveryStatus"), new CheckoutRecoveryStatusViewModel(
                checkoutSettings,
                merchelloSettings.Store,
                code,
                heading,
                customerMessage)
            {
                Culture = recoveryCulture,
                LocalizedStrings = recoveryStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
        }

        var validatedBasket = validationResult.ResultObject;
        if (!string.IsNullOrWhiteSpace(validatedBasket.Culture) &&
            !string.Equals(validatedBasket.Culture, recoveryCulture, StringComparison.OrdinalIgnoreCase))
        {
            (recoveryCulture, recoveryStrings) = await ResolveLocalizationAsync(validatedBasket.Culture, ct);
        }

        // Mail scanners open every link in an email. Only the button on this page, which a person presses, restores
        // the basket and stops the reminders.
        if (!await IsPostedFromOwnPageAsync())
        {
            return View(ResolveCheckoutViewName("Checkout/RecoveryContinue"), new CheckoutRecoveryStatusViewModel(
                checkoutSettings,
                merchelloSettings.Store,
                "continue",
                Localize(recoveryStrings, "checkout.recoveryContinueHeading", "Your basket is waiting for you"),
                Localize(recoveryStrings, "checkout.recoveryContinueMessage", "We saved your basket. Continue to the checkout to complete your order."))
            {
                Culture = recoveryCulture,
                LocalizedStrings = recoveryStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
        }

        var isGuestOnlyRecovery = checkoutSettings.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly
            && !BasketHasSubscriptionLineItem(validatedBasket)
            && !await checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = validatedBasket },
                ct);

        var currentMember = isGuestOnlyRecovery ? null : await memberManager.GetCurrentMemberAsync();
        var isOwnerAuthenticated = false;
        if (validatedBasket.CustomerId.HasValue && currentMember != null && customerService != null)
        {
            var signedInCustomer = await customerService.GetByMemberKeyAsync(currentMember.Key, ct);
            isOwnerAuthenticated = signedInCustomer != null && signedInCustomer.Id == validatedBasket.CustomerId.Value;
        }

        var isUnownedCustomerBasket = validatedBasket.CustomerId.HasValue && !isOwnerAuthenticated;

        // Protect saved street/phone/email PII and B2B TaxExempt privileges when an unauthenticated device
        // or different logged-in member opens a customer-owned recovery link: they get a copy of the items
        // and the original customer basket stays as it is.
        var restored = await RecoveryLinkRestorer.RestoreAsync(
            token,
            validatedBasket,
            isUnownedCustomerBasket,
            countsCopyAsRecovered: true,
            abandonedCheckoutService,
            checkoutService,
            checkoutSessionService,
            ct);
        if (restored.Basket == null)
        {
            var message = restored.ErrorMessage ?? "Unable to recover basket.";
            logger.LogInformation("Checkout recovery link failed: {Message}", message);

            var (code, heading, customerMessage) = ClassifyRecoveryFailure(message, recoveryStrings);
            return View(ResolveCheckoutViewName("Checkout/RecoveryStatus"), new CheckoutRecoveryStatusViewModel(
                checkoutSettings,
                merchelloSettings.Store,
                code,
                heading,
                customerMessage)
            {
                Culture = recoveryCulture,
                LocalizedStrings = recoveryStrings,
                StoreKey = ActiveStoreKey,
                StoreHomeUrl = StoreHomeUrl,
                CheckoutBaseUrl = CheckoutBaseUrl,
                LayoutViewName = ResolveCheckoutLayoutName()
            });
        }

        var basket = restored.Basket;
        var recoveryWarnings = restored.Warnings;
        if (restored.HasSetAsideBasket)
        {
            recoveryWarnings.Add(Localize(
                recoveryStrings, "checkout.recoveryBasketKeptSeparate", RestoredRecoveryBasket.SetAsideBasketWarning));
        }

        var sessionShipping = basket.ShippingAddress ?? new Address();

        EnsureBasketCookie(basket, merchelloSettings);
        if (!string.IsNullOrWhiteSpace(sessionShipping.CountryCode))
        {
            storefrontContext.SetShippingCountry(
                sessionShipping.CountryCode,
                sessionShipping.CountyState?.RegionCode);
        }

        if (!string.IsNullOrWhiteSpace(basket.Currency))
        {
            storefrontContext.SetCurrency(basket.Currency);
        }

        // Check item stock & shipping availability after recovery
        var availability = await storefrontContext.GetBasketAvailabilityAsync(
            basket.LineItems,
            sessionShipping.CountryCode,
            sessionShipping.CountyState?.RegionCode,
            ct);
        var unavailableCount = availability.Items.Count(i => !i.HasStock || !i.CanShipToLocation);
        if (unavailableCount > 0)
        {
            recoveryWarnings.Add(unavailableCount == 1
                ? Localize(recoveryStrings, "checkout.recoveryUnavailableItemSingle", "1 item in your basket is currently out of stock or unavailable for your region.")
                : Localize(recoveryStrings, "checkout.recoveryUnavailableItemsPlural", "{0} items in your basket are currently out of stock or unavailable for your region.")
                    .Replace("{0}", unavailableCount.ToString(CultureInfo.InvariantCulture)));
        }

        var notice = isUnownedCustomerBasket && !isGuestOnlyRecovery
            ? Localize(recoveryStrings, "checkout.recoveryRestoredGuestNotice", "Your saved basket has been restored. Sign in to use your saved shipping and billing details.")
            : Localize(recoveryStrings, "checkout.recoveryRestoredNotice", "Welcome back! Your saved basket has been restored.");

        SetRecoveryNoticeCookie(notice, recoveryWarnings, merchelloSettings);

        return Redirect(StoreRoutingHelper.BuildCheckoutUrl(HttpContext, "information"));
    }

    /// <summary>
    /// Whether the shopper pressed the button on the page of the recovery link. An expired form shows the page again.
    /// </summary>
    private async Task<bool> IsPostedFromOwnPageAsync()
    {
        if (!HttpMethods.IsPost(Request.Method))
        {
            return false;
        }

        try
        {
            await HttpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(HttpContext);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    private static (string Code, string Heading, string Message) ClassifyRecoveryFailure(
        string message,
        Dictionary<string, string> localizedStrings)
    {
        string Localize(string key, string fallback) =>
            localizedStrings.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

        if (message == QuoteAvailability.ExpiredMessage)
        {
            return ("quote-expired",
                Localize("checkout.recoveryQuoteExpiredHeading", "This quote has expired"),
                Localize("checkout.recoveryQuoteExpiredMessage", "The prices in this quote are no longer valid. Contact us if you would like a new quote."));
        }

        if (message == QuoteAvailability.UnavailableMessage)
        {
            return ("quote-unavailable",
                Localize("checkout.recoveryQuoteUnavailableHeading", "This quote is no longer available"),
                Localize("checkout.recoveryQuoteUnavailableMessage", "This quote has been withdrawn. Contact us if you would like a new quote."));
        }

        if (message.Contains("expired", StringComparison.OrdinalIgnoreCase))
        {
            return ("expired",
                Localize("checkout.recoveryExpiredHeading", "This recovery link has expired"),
                Localize("checkout.recoveryExpiredMessage", "For your security, basket recovery links expire automatically. You can return to the store to start a new order."));
        }

        if (message.Contains("completed", StringComparison.OrdinalIgnoreCase))
        {
            return ("already-completed",
                Localize("checkout.recoveryCompletedHeading", "This order has already been completed"),
                Localize("checkout.recoveryCompletedMessage", "Good news — the checkout associated with this link has already been completed."));
        }

        if (message.Contains("no longer exists", StringComparison.OrdinalIgnoreCase))
        {
            return ("basket-missing",
                Localize("checkout.recoveryMissingHeading", "Your saved basket is no longer available"),
                Localize("checkout.recoveryMissingMessage", "The items from this saved basket are no longer available. Return to the store to browse our products."));
        }

        return ("invalid",
            Localize("checkout.recoveryNotFoundHeading", "Recovery link not found"),
            Localize("checkout.recoveryNotFoundMessage", "We couldn't find a saved basket matching this link. Please check the link in your email or return to the store."));
    }

    private void SetRecoveryNoticeCookie(string notice, List<string> warnings, MerchelloSettings merchelloSettings)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new { notice, warnings });
        Response.Cookies.Append(
            RecoveryNoticeCookieName,
            payload,
            StorefrontCookieHelper.BuildAppendOptions(
                merchelloSettings.Cookies,
                HttpContext,
                expires: DateTimeOffset.UtcNow.AddMinutes(5),
                httpOnly: true));
    }

    private (string? Notice, List<string> Warnings) ConsumeRecoveryNoticeCookie(MerchelloSettings merchelloSettings)
    {
        if (!Request.Cookies.TryGetValue(RecoveryNoticeCookieName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return (null, []);
        }

        Response.Cookies.Delete(
            RecoveryNoticeCookieName,
            StorefrontCookieHelper.BuildDeleteOptions(merchelloSettings.Cookies, HttpContext, httpOnly: true));

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var notice = doc.RootElement.TryGetProperty("notice", out var nEl) ? nEl.GetString() : null;
            var warnings = new List<string>();
            if (doc.RootElement.TryGetProperty("warnings", out var wEl) && wEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in wEl.EnumerateArray())
                {
                    var text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        warnings.Add(text);
                    }
                }
            }

            return (notice, warnings);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, []);
        }
    }

    private void EnsureBasketCookie(Basket basket, MerchelloSettings? merchelloSettings = null)
    {
        // Always set the basket cookie during recovery so logged-out devices (e.g., mobile)
        // can load a previously logged-in customer's recovered basket.
        Response.Cookies.Append(
            BasketCookieName,
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                (merchelloSettings ?? _merchelloSettings).Cookies,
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

    private static bool IsSafeConfirmationRedirectTarget(
        string url,
        string? storeWebsiteUrl,
        string? requestHost)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Contains('\r') || url.Contains('\n'))
        {
            return false;
        }

        if (url.StartsWith('/'))
        {
            return !url.StartsWith("//", StringComparison.Ordinal) &&
                   !url.StartsWith("/\\", StringComparison.Ordinal) &&
                   Uri.TryCreate(url, UriKind.Relative, out _);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestHost) &&
            string.Equals(uri.Host, requestHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(storeWebsiteUrl) &&
            Uri.TryCreate(storeWebsiteUrl.Trim(), UriKind.Absolute, out var websiteUri) &&
            string.Equals(uri.Host, websiteUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool BasketHasSubscriptionLineItem(Basket? basket) =>
        basket?.LineItems.Any(li =>
            li.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.IsSubscription, out var value) &&
            value.UnwrapJsonElement() is var unwrapped &&
            (unwrapped is true || (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed))) == true;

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
