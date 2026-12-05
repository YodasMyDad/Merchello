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
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Models;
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
/// Renders checkout pages using fixed views from the Merchello RCL.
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
    IAbandonedCheckoutService? abandonedCheckoutService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IRateLimiter? rateLimiter = null)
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
                Response.Cookies.Delete(Core.Constants.Cookies.BasketId);
                HttpContext.Items.Remove("merchello:Basket");
            }

            // Check if we should redirect to custom confirmation URL
            if (confirmation != null && !string.IsNullOrWhiteSpace(checkoutSettings.ConfirmationRedirectUrl))
            {
                var encodedNumber = Uri.EscapeDataString((string)confirmation.InvoiceNumber);
                var redirectUrl = checkoutSettings.ConfirmationRedirectUrl + "?invoiceId=" + confirmation.InvoiceId + "&invoiceNumber=" + encodedNumber;
                return Redirect(redirectUrl);
            }

            // Enrich confirmation DTO in its locked invoice currency (the currency actually charged).
            // Never apply the storefront store->display exchange rate directly to already-converted presentment invoice amounts.
            var confirmationDecimalPlaces = 2;
            if (confirmation != null)
            {
                var displayContext = await storefrontContext.GetDisplayContextAsync(ct);

                var currency = string.IsNullOrWhiteSpace(confirmation.DisplayCurrencyCode)
                    ? merchelloSettings.StoreCurrencyCode
                    : confirmation.DisplayCurrencyCode;
                var currencyInfo = currencyService.GetCurrency(currency);
                var symbol = string.IsNullOrWhiteSpace(confirmation.CurrencySymbol)
                    ? currencyInfo.Symbol
                    : confirmation.CurrencySymbol;
                confirmationDecimalPlaces = currencyInfo.DecimalPlaces;
                var format = $"N{confirmationDecimalPlaces}";

                confirmation.ExchangeRate = 1m;
                confirmation.DisplayCurrencyCode = currency;
                confirmation.DisplayCurrencySymbol = symbol;
                confirmation.DisplayPricesIncTax = displayContext.DisplayPricesIncTax;

                // Ensure display amounts match the locked invoice amounts directly
                confirmation.DisplayTotal = confirmation.Total;
                confirmation.DisplaySubTotal = confirmation.SubTotal;
                confirmation.DisplayShipping = confirmation.Shipping;
                confirmation.DisplayTax = confirmation.Tax;
                confirmation.DisplayDiscount = confirmation.Discount;

                confirmation.FormattedDisplayTotal = $"{symbol}{confirmation.DisplayTotal.ToString(format)}";
                confirmation.FormattedDisplaySubTotal = $"{symbol}{confirmation.DisplaySubTotal.ToString(format)}";
                confirmation.FormattedDisplayShipping = $"{symbol}{confirmation.DisplayShipping.ToString(format)}";
                confirmation.FormattedDisplayTax = $"{symbol}{confirmation.DisplayTax.ToString(format)}";
                confirmation.FormattedDisplayDiscount = $"{symbol}{confirmation.DisplayDiscount.ToString(format)}";

                if (displayContext.DisplayPricesIncTax && confirmation.DisplayTax > 0)
                {
                    confirmation.TaxIncludedMessage = $"Including {symbol}{confirmation.DisplayTax.ToString(format)} in taxes";
                }

                foreach (var li in confirmation.LineItems)
                {
                    li.DisplayUnitPrice = li.UnitPrice;
                    li.DisplayLineTotal = li.LineTotal;
                    li.FormattedDisplayUnitPrice = $"{symbol}{li.DisplayUnitPrice.ToString(format)}";
                    li.FormattedDisplayLineTotal = $"{symbol}{li.DisplayLineTotal.ToString(format)}";
                }

                foreach (var li in confirmation.LineItems)
                {
                    var displayUnitPriceWithAddons = li.GetDisplayLineItemUnitPriceWithAddons(confirmation.LineItems);
                    var displayLineTotalWithAddons = li.GetDisplayLineItemTotalWithAddons(confirmation.LineItems);
                    li.DisplayUnitPriceWithAddons = displayUnitPriceWithAddons;
                    li.DisplayLineTotalWithAddons = displayLineTotalWithAddons;
                    li.FormattedDisplayUnitPriceWithAddons = $"{symbol}{displayUnitPriceWithAddons.ToString(format)}";
                    li.FormattedDisplayLineTotalWithAddons = $"{symbol}{displayLineTotalWithAddons.ToString(format)}";
                }

                // Calculate tax-inclusive subtotal from line items
                var (rawTaxInclusiveSubTotal, productItemCount) = confirmation.LineItems
                    .GetRawTaxInclusiveSubTotal(displayContext.DisplayPricesIncTax, currencyService, currency);

                // Calculate tax-inclusive shipping and discount for reconciliation
                decimal taxInclusiveShipping = confirmation.DisplayShipping;
                decimal taxInclusiveDiscount = confirmation.DisplayDiscount;

                if (displayContext.DisplayPricesIncTax)
                {
                    if (displayContext.IsShippingTaxable && confirmation.DisplayShipping > 0)
                    {
                        var shippingTaxRate = displayContext.ShippingTaxRate ?? confirmation.EffectiveShippingTaxRate;

                        if (shippingTaxRate.HasValue && shippingTaxRate.Value > 0)
                        {
                            taxInclusiveShipping = currencyService.Round(
                                confirmation.DisplayShipping * (1 + (shippingTaxRate.Value / 100m)),
                                currency);

                            confirmation.DisplayShipping = taxInclusiveShipping;
                            confirmation.FormattedDisplayShipping = $"{symbol}{taxInclusiveShipping.ToString(format)}";
                        }
                    }

                    taxInclusiveDiscount = DisplayCurrencyExtensions.CalculateConfirmationTaxInclusiveDiscount(
                        confirmation.LineItems, confirmation.DisplayDiscount, currencyService, currency);
                }

                // Use centralized reconciliation method
                var taxInclusiveSubTotal = DisplayCurrencyExtensions.ReconcileTaxInclusiveSubTotal(
                    rawTaxInclusiveSubTotal,
                    productItemCount,
                    confirmation.DisplayTotal,
                    taxInclusiveShipping,
                    taxInclusiveDiscount);

                confirmation.TaxInclusiveDisplaySubTotal = taxInclusiveSubTotal;
                confirmation.FormattedTaxInclusiveDisplaySubTotal = $"{symbol}{taxInclusiveSubTotal.ToString(format)}";
                confirmation.TaxInclusiveDisplayDiscount = taxInclusiveDiscount;
                confirmation.FormattedTaxInclusiveDisplayDiscount = $"{symbol}{taxInclusiveDiscount.ToString(format)}";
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
                CurrencyDecimalPlaces = confirmationDecimalPlaces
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
        return await RenderSinglePageCheckoutAsync(checkoutSettings, merchelloSettings, ct);
    }

    /// <summary>
    /// Renders the single-page checkout view.
    /// </summary>
    private async Task<IActionResult> RenderSinglePageCheckoutAsync(
        CheckoutSettings checkoutSettings,
        MerchelloSettings merchelloSettings,
        CancellationToken ct)
    {
        // Load basket
        var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);

        if (basket == null || basket.LineItems.Count == 0)
        {
            // Redirect to cart or home if no basket
            return Redirect("/");
        }

        // Get full display context (currency + tax-inclusive settings)
        var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
        var displayCurrencyCode = displayContext.CurrencyCode;
        var displayCurrencySymbol = displayContext.CurrencySymbol;
        var exchangeRate = displayContext.ExchangeRate;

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

        // Determine default country - prioritize storefront cookie (user's current selection) over saved data
        var storefrontLocation = await storefrontContext.GetShippingLocationAsync(ct);

        var defaultCountryCode = storefrontLocation.CountryCode
            ?? session?.ShippingAddress?.CountryCode
            ?? basket.ShippingAddress?.CountryCode
            ?? merchelloSettings.DefaultShippingCountry
            ?? "US";

        var defaultStateCode = storefrontLocation.RegionCode
            ?? session?.ShippingAddress?.CountyState?.RegionCode
            ?? basket.ShippingAddress?.CountyState?.RegionCode;

        // Initialize checkout with default country to get shipping groups (depends on basket)
        List<ShippingGroupDto>? shippingGroups = null;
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
                // Update basket with calculated totals
                basket = initResult.ResultObject.Basket;

                // Get shipping groups with selections - use display context for tax-inclusive pricing
                shippingGroups = MapOrderGroupsToDto(
                    initResult.ResultObject.GroupingResult,
                    displayCurrencySymbol,
                    initResult.ResultObject.AutoSelectedShippingOptions,
                    displayContext,
                    currencyService,
                    basket.EffectiveShippingTaxRate);
            }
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

        // Calculate display amounts using centralized method (includes tax-inclusive calculations and GROSS reconciliation)
        var displayAmounts = basket.GetDisplayAmounts(displayContext, currencyService);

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
            DisplayTotal = displayAmounts.Total,
            DisplaySubTotal = displayAmounts.SubTotal,
            DisplayShipping = displayAmounts.Shipping,
            DisplayTax = displayAmounts.Tax,
            DisplayDiscount = displayAmounts.Discount,
            // Tax-inclusive display properties (use reconciled values from DisplayAmounts)
            DisplayPricesIncTax = displayAmounts.DisplayPricesIncTax,
            TaxInclusiveDisplaySubTotal = displayAmounts.TaxInclusiveSubTotal,
            FormattedTaxInclusiveDisplaySubTotal = $"{displayCurrencySymbol}{displayAmounts.TaxInclusiveSubTotal.ToString($"N{displayContext.DecimalPlaces}")}",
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

        return Redirect("/checkout/information");
    }

    private void EnsureBasketCookie(Basket basket)
    {
        // Always set the basket cookie during recovery so logged-out devices (e.g., mobile)
        // can load a previously logged-in customer's recovered basket.
        Response.Cookies.Append(
            Core.Constants.Cookies.BasketId,
            basket.Id.ToString(),
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddDays(30),
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax
            });
    }

    private static List<ShippingGroupDto> MapOrderGroupsToDto(
        Core.Checkout.Strategies.Models.OrderGroupingResult result,
        string currencySymbol,
        Dictionary<Guid, string>? selectedOptions,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService,
        decimal? effectiveShippingTaxRate = null)
    {
        var exchangeRate = displayContext.ExchangeRate;

        // Use basket's effective shipping tax rate when context rate is null (proportional mode)
        var effectiveContext = displayContext.ShippingTaxRate.HasValue
            ? displayContext
            : displayContext with { ShippingTaxRate = effectiveShippingTaxRate };

        return result.Groups.Select(group => new ShippingGroupDto
        {
            GroupId = group.GroupId,
            GroupName = group.GroupName,
            WarehouseId = group.WarehouseId,
            LineItems = group.LineItems.Select(li =>
            {
                var lineTotal = li.Amount * li.Quantity;
                var displayLineTotal = currencyService.Round(lineTotal * exchangeRate, displayContext.CurrencyCode);
                return new ShippingGroupLineItemDto
                {
                    Id = li.LineItemId,
                    Sku = li.Sku ?? "",
                    Name = li.Name,
                    ProductRootName = li.ProductRootName,
                    SelectedOptions = li.SelectedOptions
                        .Select(o => new SelectedOptionDto
                        {
                            OptionName = o.OptionName,
                            ValueName = o.ValueName
                        }).ToList(),
                    Quantity = li.Quantity,
                    Amount = displayLineTotal,
                    FormattedAmount = currencyService.FormatWithSymbol(displayLineTotal, currencySymbol, displayContext.DecimalPlaces)
                };
            }).ToList(),
            ShippingOptions = group.AvailableShippingOptions.Select(opt =>
            {
                var displayCost = DisplayCurrencyExtensions.GetDisplayShippingOptionCost(
                    opt.Cost, effectiveContext, currencyService);
                return new CheckoutShippingOptionDto
                {
                    Id = opt.ShippingOptionId,
                    Name = opt.Name,
                    DaysFrom = opt.DaysFrom,
                    DaysTo = opt.DaysTo,
                    IsNextDay = opt.IsNextDay,
                    Cost = displayCost,
                    FormattedCost = currencyService.FormatWithSymbol(displayCost, currencySymbol, displayContext.DecimalPlaces),
                    DeliveryDescription = opt.DeliveryTimeDescription,
                    ProviderKey = opt.ProviderKey,
                    SelectionKey = opt.SelectionKey,
                    ServiceCode = opt.ServiceCode,
                    EstimatedDeliveryDate = opt.EstimatedDeliveryDate,
                    IsFallbackRate = opt.IsFallbackRate,
                    FallbackReason = opt.FallbackReason
                };
            }).ToList(),
            SelectedShippingOptionId = selectedOptions?.TryGetValue(group.GroupId, out var selectedId) == true
                ? selectedId
                : group.SelectedShippingOptionId,
            HasFallbackRates = group.AvailableShippingOptions.Any(o => o.IsFallbackRate)
        }).ToList();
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
