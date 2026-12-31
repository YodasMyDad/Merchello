using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Checkout.Notifications;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.OrderGrouping;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Upsells.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

public partial class CheckoutService(
    ILineItemService lineItemService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IHttpContextAccessor httpContextAccessor,
    IBasketCalculationService basketCalculationService,
    IOrderConfirmationService orderConfirmationService,
    ICheckoutProtocolStateService checkoutProtocolStateService,
    IShippingCostResolver shippingCostResolver,
    BasketFactory basketFactory,
    LineItemFactory lineItemFactory,
    AddressFactory addressFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<MerchelloSettings> settings,
    IOrderGroupingStrategyResolver orderGroupingStrategyResolver,
    IProductService productService,
    IWarehouseService warehouseService,
    IInvoiceService invoiceService,
    ILocalityCatalog localityCatalog,
    ICheckoutSessionService checkoutSessionService,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    ILogger<CheckoutService> logger,
    ILocationsService? locationsService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerService? customerService = null,
    IAbandonedCheckoutService? abandonedCheckoutService = null,
    Lazy<ICheckoutDiscountService>? checkoutDiscountService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IPriceFreezerService? priceFreezerService = null,
    IStoreContext? storeContext = null,
    IPriceResolutionService? priceResolutionService = null,
    IProductPricingResolver? productPricingResolver = null,
    IProductAdapter? productAdapter = null,
    ICustomLineItemFileService? customLineItemFileService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICustomerSegmentService? customerSegmentService = null,
    IShippingProviderManager? shippingProviderManager = null,
    IOrderAttributionService? orderAttributionService = null,
    ISellingPlanService? sellingPlanService = null,
    ITaxService? taxService = null) : ICheckoutService, IAgentCheckoutBuyerService, ILineQuantityService
{
    private static readonly HashSet<string> ReservedExtendedDataKeys = new(
        typeof(Constants.ExtendedDataKeys)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Concat(["AddonOptionId", "AddonValueId", "WeightKg", "AutoAddedByUpsellRule", "AutoAddedForProduct"]),
        StringComparer.OrdinalIgnoreCase);

    private readonly ILocationsService _locationsService = locationsService ?? new NoopLocationsService();
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    private const string BasketCacheKey = "merchello:Basket";

    /// <summary>One text for every reason, so that it does not say whether the address is known.</summary>
    private const string AccountNotCreatedMessage =
        "We could not create a new account with these details. If this email address already has an account or an earlier order, we have sent it a link to open the account. You can also sign in or continue as a guest.";

    private const string AccountNotCreatedNoEmailMessage =
        "We could not create a new account with these details. If you already have an account or an earlier order with this email address, please contact us to open the account. You can also sign in or continue as a guest.";

    private static async Task<string> GetAccountNotCreatedMessageAsync(ICheckoutMemberService memberService, CancellationToken ct) =>
        await memberService.SendsAccountLinkEmailsAsync(ct) ? AccountNotCreatedMessage : AccountNotCreatedNoEmailMessage;

    /// <summary>
    /// Add line item to the basket
    /// </summary>
    /// <param name="basket"></param>
    /// <param name="newLineItem"></param>
    /// <param name="countryCode"></param>
    /// <param name="cancellationToken"></param>
    public async Task AddToBasketAsync(Basket basket, LineItem newLineItem, string countryCode, CancellationToken cancellationToken = default)
    {
        if (QuotedBasket.IsQuote(basket))
        {
            basket.Errors.Add(new BasketError { Message = QuotedBasket.LockedMessage, RelatedLineItemId = newLineItem.Id });
            return;
        }

        if (newLineItem.Quantity <= 0 || newLineItem.Quantity > Constants.Basket.MaxLineItemQuantity)
        {
            basket.Errors.Add(new BasketError
            {
                Message = newLineItem.Quantity <= 0
                    ? "Quantity is less than or equal to zero"
                    : $"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}",
                RelatedLineItemId = newLineItem.Id
            });
            return;
        }

        // Load product for notification and catalog validation (only for product line items)
        Products.Models.Product? product = null;
        if (newLineItem.ProductId.HasValue)
        {
            product = await productService.GetProduct(
                new Products.Services.Parameters.GetProductParameters
                {
                    ProductId = newLineItem.ProductId.Value,
                    IncludeProductRoot = true,
                    NoTracking = true
                },
                cancellationToken);

            if (product != null)
            {
                if (product.ProductRoot != null && !product.ProductRoot.IsCurrentlyPublished())
                {
                    basket.Errors.Add(new BasketError
                    {
                        Message = "This product is not currently available for purchase",
                        RelatedLineItemId = newLineItem.Id
                    });
                    return;
                }

                if (!await IsProductAllowedInActiveStoreAsync(product.ProductRootId, cancellationToken))
                {
                    basket.Errors.Add(new BasketError
                    {
                        Message = "This product is not available in this store",
                        RelatedLineItemId = newLineItem.Id
                    });
                    return;
                }
            }
            else if (productAdapter != null)
            {
                var snapshot = await productAdapter.GetProductSnapshotAsync(newLineItem.ProductId.Value, cancellationToken);
                if (snapshot != null && !snapshot.IsAvailableForPurchase)
                {
                    basket.Errors.Add(new BasketError
                    {
                        Message = "This product is not currently available for purchase",
                        RelatedLineItemId = newLineItem.Id
                    });
                    return;
                }
            }
        }

        await BundleDigitalParts.MarkAsync(efCoreScopeProvider, [newLineItem], cancellationToken);

        // Resolve Market / Fixed Price List / dynamic IProductPricingResolver unit price before freezing or adding
        if (newLineItem.LineItemType == LineItemType.Product && newLineItem.ProductId.HasValue)
        {
            await ApplyResolvedUnitPriceAsync(basket, newLineItem, product, countryCode, cancellationToken);
        }

        // Publish adding notification (cancelable) - only for product line items
        if (product != null)
        {
            var addingNotification = new BasketItemAddingNotification(basket, newLineItem, product, newLineItem.Quantity);
            if (await notificationPublisher.PublishCancelableAsync(addingNotification, cancellationToken))
            {
                basket.Errors.Add(new BasketError
                {
                    Message = addingNotification.CancelReason ?? "Add to basket cancelled by notification handler",
                    RelatedLineItemId = newLineItem.Id
                });
                return;
            }
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var incomingQuantity = newLineItem.Quantity;
        var incomingCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(newLineItem.CustomPropertiesJson);
        var incomingAddonSig = newLineItem.GetAddonSelectionSignature() ?? string.Empty;
        var incomingSellingPlanKey = newLineItem.GetSellingPlanMergeKey();
        var existingMatchingLine = basket.LineItems.FirstOrDefault(li =>
            li.LineItemType == newLineItem.LineItemType &&
            string.Equals(li.Sku, newLineItem.Sku, StringComparison.Ordinal) &&
            string.Equals(li.GetAddonSelectionSignature() ?? string.Empty, incomingAddonSig, StringComparison.Ordinal) &&
            string.Equals(CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(li.CustomPropertiesJson), incomingCustomHash, StringComparison.Ordinal) &&
            string.Equals(li.GetSellingPlanMergeKey(), incomingSellingPlanKey, StringComparison.Ordinal));
        var wasAlreadyFrozen = existingMatchingLine?.FrozenUnitPrice.HasValue == true;

        basket.Errors = lineItemService.AddLineItem(basket.LineItems, newLineItem)
            .Select(x => new BasketError { Message = x, RelatedLineItemId = newLineItem.Id}).ToList();
        if (basket.Errors.Any())
        {
            return;
        }

        // Re-resolve quantity-tiered Market / Price List pricing when merging increased line quantity (before freezing)
        var targetLineItem = basket.LineItems.FirstOrDefault(li => li.Id == newLineItem.Id) ?? newLineItem;
        if (targetLineItem.LineItemType == LineItemType.Product &&
            targetLineItem.ProductId.HasValue &&
            !wasAlreadyFrozen)
        {
            if (targetLineItem.Quantity > incomingQuantity)
            {
                if (product != null)
                {
                    targetLineItem.Amount = product.GetEffectiveSalePricing().EffectivePrice;
                }
                await ApplyResolvedUnitPriceAsync(
                    basket,
                    targetLineItem,
                    product,
                    countryCode,
                    cancellationToken,
                    isRefresh: true);
            }

            if (effectiveSettings.FreezeBasketPrices &&
                priceFreezerService != null &&
                !targetLineItem.FrozenUnitPrice.HasValue)
            {
                priceFreezerService.FreezePrice(targetLineItem, targetLineItem.Amount);
            }
        }
        else if (wasAlreadyFrozen)
        {
            await RepriceFrozenLineForQuantityAsync(
                basket,
                targetLineItem,
                existingMatchingLine!.Quantity,
                product,
                countryCode,
                cancellationToken);
        }

        await CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = countryCode }, cancellationToken);

        if (checkoutDiscountService != null)
        {
            await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                basket,
                countryCode,
                cancellationToken);
        }

        basket.DateUpdated = DateTime.UtcNow;

        // Publish added notification (informational) - only for product line items
        if (product != null)
        {
            // The line can now hold more units than were added
            await notificationPublisher.PublishAsync(new BasketItemAddedNotification(basket, newLineItem, product, incomingQuantity), cancellationToken);
        }
    }

    /// <summary>
    /// Remove item from basket
    /// </summary>
    /// <param name="basket"></param>
    /// <param name="lineItemId"></param>
    /// <param name="countryCode"></param>
    /// <param name="cancellationToken"></param>
    public async Task RemoveFromBasketAsync(Basket basket, Guid lineItemId, string? countryCode, CancellationToken cancellationToken = default)
    {
        var itemToRemove = basket.LineItems.FirstOrDefault(item => item.Id == lineItemId);
        if (itemToRemove != null)
        {
            var removingNotification = new BasketItemRemovingNotification(basket, itemToRemove);
            if (await notificationPublisher.PublishCancelableAsync(removingNotification, cancellationToken))
            {
                basket.Errors.Add(new()
                {
                    Message = removingNotification.CancelReason ?? "Item removal was cancelled",
                    RelatedLineItemId = lineItemId
                });
                return;
            }

            basket.LineItems.Remove(itemToRemove);

            // Remove dependent add-on and linked discount line items (prefer ParentLineItemId over SKU for duplicate SKUs)
            var dependentItems = basket.LineItems
                .Where(li => li.IsAddonLinkedToParent(itemToRemove)
                    || IsDiscountLinkedToBasketItem(li, itemToRemove))
                .ToList();

            foreach (var dep in dependentItems)
            {
                basket.LineItems.Remove(dep);
            }

            await CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = countryCode }, cancellationToken);

            if (checkoutDiscountService != null)
            {
                await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                    basket,
                    countryCode,
                    cancellationToken);
            }

            basket.DateUpdated = DateTime.UtcNow;

            await notificationPublisher.PublishAsync(
                new BasketItemRemovedNotification(basket, itemToRemove), cancellationToken);
        }
        else
        {
            basket.Errors.Add(new()
            {
                Message = "Unable to find line item to remove",
                RelatedLineItemId = lineItemId
            });
        }
    }

    /// <summary>
    /// Calculates basket totals including subtotal, tax, shipping, and discounts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Tax Rates:</strong> This method resolves location-specific tax rates for each line item
    /// using <c>TaxService.GetApplicableRateAsync</c> (state-specific → country-level → TaxGroup default).
    /// The final order (created via <see cref="IInvoiceService.CreateOrderFromBasketAsync"/>)
    /// additionally supports external tax providers (Avalara, TaxJar) for street-level precision.
    /// </para>
    /// <para>
    /// With external tax providers, the preview tax amount may differ from the final order tax.
    /// This is expected behavior as external providers calculate precise tax based on:
    /// - Exact shipping address (street-level precision)
    /// - Product tax categories
    /// - Current tax rates from tax authority databases
    /// </para>
    /// </remarks>
    /// <param name="parameters">Parameters for calculating the basket</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task CalculateBasketAsync(CalculateBasketParameters parameters, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(parameters.SelectedPaymentProviderAlias) &&
            string.IsNullOrWhiteSpace(parameters.SelectedPaymentMethodAlias) &&
            parameters.Basket.Id != Guid.Empty)
        {
            var session = await checkoutSessionService.GetSessionAsync(parameters.Basket.Id, cancellationToken);
            if (session != null &&
                !string.IsNullOrWhiteSpace(session.SelectedPaymentProviderAlias) &&
                !string.IsNullOrWhiteSpace(session.SelectedPaymentMethodAlias))
            {
                parameters.SelectedPaymentProviderAlias = session.SelectedPaymentProviderAlias;
                parameters.SelectedPaymentMethodAlias = session.SelectedPaymentMethodAlias;
            }
        }

        if (QuotedBasket.IsQuote(parameters.Basket))
        {
            QuotedBasket.RemoveLinesOutsideQuote(parameters.Basket);
            await PrepareQuoteAsync(parameters.Basket, cancellationToken);
        }

        await basketCalculationService.CalculateBasketAsync(parameters, cancellationToken);
    }

    /// <summary>
    /// Brings a quote up to date with the exchange rate, and adds what the merchant promised to a quote that version
    /// 2.14.2 put in the basket.
    /// </summary>
    private async Task PrepareQuoteAsync(Basket quote, CancellationToken cancellationToken)
    {
        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        var isForeign = !string.IsNullOrWhiteSpace(quote.Currency) &&
                        !string.Equals(quote.Currency, settings.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase);
        var toStoreRate = isForeign
            ? await exchangeRateCache.GetRateAsync(quote.Currency!, settings.StoreCurrencyCode, cancellationToken)
            : 1m;
        if (toStoreRate is not > 0m)
        {
            return;
        }

        if (QuotedBasket.GetTerms(quote) == null)
        {
            var draftOrderId = QuotedBasket.GetDraftOrderId(quote);
            DraftOrder? draft = null;
            await TransientDatabaseRetry.ExecuteAsync(
                async () =>
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    draft = await scope.ExecuteWithContextAsync(async db =>
                        await db.DraftOrders
                            .AsNoTracking()
                            .Include(d => d.LineItems)
                            .FirstOrDefaultAsync(d => d.Id == draftOrderId, cancellationToken));
                    scope.Complete();
                },
                logger,
                "Reading a draft order",
                cancellationToken,
                retriesSqliteLocks: false);
            if (draft == null || !DraftOrderQuoteFingerprint.BasketMatchesDraftQuote(quote, draft))
            {
                return;
            }

            QuotedBasket.SetTerms(quote, QuoteTerms.From(draft, settings) with
            {
                ToStoreRate = toStoreRate.Value,
                TotalBeforeUpgrade = currencyService.Round(quote.Total / toStoreRate.Value, draft.CurrencyCode)
            });
            var data = quote.GetProtectedExtendedData();
            data[Constants.ExtendedDataKeys.DraftOrderQuoteRevision] = DraftOrderQuoteFingerprint.Compute(draft);
            quote.SetProtectedExtendedData(data);
        }

        if (isForeign)
        {
            QuotedBasket.ApplyExchangeRate(quote, toStoreRate.Value, settings.StoreCurrencyCode, currencyService);
        }
    }

    /// <summary>
    /// Get basket for a customer or anonymous user
    /// </summary>
    /// <param name="parameters"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<Basket?> GetBasket(GetBasketParameters parameters, CancellationToken cancellationToken = default)
    {
        try
        {
            return await FindOrMergeBasketAsync(parameters, cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Another request of the same shopper changed, linked or merged the basket first, and nothing of ours was saved.
            // Start again from what is stored now: the merge may be done, or a payment may have started.
            logger.LogInformation(ex, "The basket was changed by another request while it was linked to its customer; reading it again.");
            return await FindOrMergeBasketAsync(parameters, cancellationToken);
        }
    }

    /// <summary>
    /// Until 2.17, 3.17 and 4.17 the default store kept its carts in the cookie without a store key, whatever its own key is.
    /// The first store of the shop still uses that cookie, so only a cart of this store is taken over.
    /// </summary>
    private async Task<Guid?> TakeOverOldBasketCookieAsync(HttpContext? httpContext, string basketCookieName, CancellationToken cancellationToken)
    {
        if (httpContext == null ||
            !StorefrontCookieHelper.HasOwnCookies(storeContext) ||
            !storeContext.IsDefaultStore ||
            !Guid.TryParse(httpContext.Request.Cookies[Constants.Cookies.BasketId], out var basketId))
        {
            return null;
        }

        bool isOfThisStore;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            isOfThisStore = await scope.ExecuteWithContextAsync(db =>
                db.Baskets.AnyAsync(b => b.Id == basketId && b.StoreId == storeContext.CurrentStoreId, cancellationToken));
            scope.Complete();
        }

        if (!isOfThisStore)
        {
            return null;
        }

        if (!httpContext.Response.HasStarted)
        {
            httpContext.Response.Cookies.Append(
                basketCookieName,
                basketId.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    _settings.Cookies,
                    httpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(30),
                    httpOnly: true));
            // Otherwise the cart would come back after this browser gave it up, for example by signing out
            httpContext.Response.Cookies.Delete(
                Constants.Cookies.BasketId,
                StorefrontCookieHelper.BuildDeleteOptions(_settings.Cookies, httpContext, httpOnly: true));
        }

        return basketId;
    }

    private async Task<Basket?> FindOrMergeBasketAsync(GetBasketParameters parameters, CancellationToken cancellationToken)
    {
        Basket? basket;
        var httpContext = httpContextAccessor.HttpContext;

        // Check per-request cache first (avoids redundant DB queries within the same request)
        if (httpContext?.Items.TryGetValue(BasketCacheKey, out var cached) == true && cached is Basket cachedBasket)
        {
            var storeMatches = storeContext == null ||
                               storeContext.IsAllStoresScope ||
                               cachedBasket.StoreId == storeContext.CurrentStoreId ||
                               (storeContext.IsDefaultStore && !cachedBasket.StoreId.HasValue);
            if (storeMatches && (!parameters.CustomerId.HasValue || cachedBasket.CustomerId == parameters.CustomerId))
            {
                return cachedBasket;
            }
        }

        var basketCookieName = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext);
        var basketIdCookie = httpContext?.Request.Cookies[basketCookieName];
        Guid? parsedCookieBasketId = !string.IsNullOrEmpty(basketIdCookie) && Guid.TryParse(basketIdCookie, out var parsedId)
            ? parsedId
            : null;
        parsedCookieBasketId ??= await TakeOverOldBasketCookieAsync(httpContext, basketCookieName, cancellationToken);
        if (SetAsideBasketCookie.Read(httpContext, storeContext) is { Count: > 0 } setAsideBasketIds)
        {
            parsedCookieBasketId = await ReturnToSetAsideBasketAsync(parsedCookieBasketId, setAsideBasketIds, cancellationToken);
        }

        // A quote or the checkout of an agent took the place of this guest's own cart in the basket cookie. Once that is
        // paid or cleared, the cart comes back.
        var ownCartCookieName = StorefrontCookieHelper.ResolveCookieName(QuotedBasket.OwnCartCookie, storeContext);
        var returnsToOwnCart = false;
        if (Guid.TryParse(httpContext?.Request.Cookies[ownCartCookieName], out var ownCartId) &&
            !await BasketExistsAsync(parsedCookieBasketId, cancellationToken))
        {
            parsedCookieBasketId = ownCartId;
            returnsToOwnCart = true;
        }

        // Under GuestCheckoutPolicy.GuestOnly, never bind or merge an ambient host-site Umbraco member
        // onto a physical basket (digital and subscription items still require an authenticated member).
        var isGuestOnlyAmbientLookup = !parameters.CustomerId.HasValue &&
            await IsGuestOnlyCheckoutPolicyAsync(cancellationToken);

        // Automatically propagate authenticated member CustomerId when caller did not specify one
        Guid? resolvedCustomerId = parameters.CustomerId
            ?? (isGuestOnlyAmbientLookup
                ? null
                : await ResolveAuthenticatedCustomerIdAsync(httpContext, cancellationToken));

        Basket? anonBasket = null;
        Basket? userBasket = null;
        var needsRecalculationAfterMerge = false;
        var mergedIntoUserBasket = false;
        Dictionary<Guid, int> frozenBeforeMerge = [];
        var linkedAnonymousBasketToCustomer = false;
        var needsMerge = false;
        var rejectedUnauthenticatedOwnedCookie = false;

        if (isGuestOnlyAmbientLookup)
        {
            if (parsedCookieBasketId.HasValue)
            {
                using (var guestReadScope = efCoreScopeProvider.CreateScope())
                {
                    anonBasket = await guestReadScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, b => b.StoreId)
                            .FirstOrDefaultAsync(b => b.Id == parsedCookieBasketId.Value, cancellationToken));
                    guestReadScope.Complete();
                }

                if (anonBasket != null &&
                    !QuotedBasket.IsQuote(anonBasket) &&
                    await BasketRequiresMemberAccountAsync(anonBasket, cancellationToken))
                {
                    resolvedCustomerId = await ResolveAuthenticatedCustomerIdAsync(httpContext, cancellationToken);
                }
            }
            else
            {
                var candidateCustomerId = await ResolveAuthenticatedCustomerIdAsync(httpContext, cancellationToken);
                if (candidateCustomerId.HasValue)
                {
                    Basket? candidateUserBasket;
                    using (var candidateScope = efCoreScopeProvider.CreateScope())
                    {
                        candidateUserBasket = await candidateScope.ExecuteWithContextAsync(async db =>
                            await db.Baskets
                                .AsNoTracking()
                                .ApplyStoreScope(storeContext, b => b.StoreId)
                                .Where(AgentBasket.IsOwnBasket)
                                .Where(QuotedBasket.IsOrdinary)
                                .OrderByDescending(b => b.DateUpdated)
                                .FirstOrDefaultAsync(b => b.CustomerId == candidateCustomerId.Value, cancellationToken));
                        candidateScope.Complete();
                    }

                    if (candidateUserBasket != null &&
                        await BasketRequiresMemberAccountAsync(candidateUserBasket, cancellationToken))
                    {
                        resolvedCustomerId = candidateCustomerId;
                        userBasket = candidateUserBasket;
                    }
                }
            }
        }

        // Pure WAL-concurrent read scope: 99.9% of GetBasket calls never write and should never take a SQLite write lock.
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            basket = await readScope.ExecuteWithContextAsync(async db =>
            {
                var scopedBaskets = db.Baskets.AsNoTracking().ApplyStoreScope(storeContext, b => b.StoreId);

                if (resolvedCustomerId.HasValue && userBasket == null)
                {
                    // A quote is never the customer's own cart: only the payment link opens it.
                    // When a member has a set-aside basket and empties the recovered one (N-246), prefer the non-empty basket.
                    var memberBaskets = await scopedBaskets
                        .Where(AgentBasket.IsOwnBasket)
                        .Where(QuotedBasket.IsOrdinary)
                        .Where(b => b.CustomerId == resolvedCustomerId)
                        .OrderByDescending(b => b.DateUpdated) // An older one is set aside, see KeepApartAsync
                        .ToListAsync(cancellationToken);
                    userBasket = memberBaskets.FirstOrDefault(b => b.LineItems.Count > 0) ?? memberBaskets.FirstOrDefault();
                }

                if (parsedCookieBasketId.HasValue && anonBasket == null)
                {
                    anonBasket = await scopedBaskets
                        .FirstOrDefaultAsync(b => b.Id == parsedCookieBasketId.Value, cancellationToken);
                }

                // The checkout of an agent stays one basket for everyone with its link, see below, until its session ends.
                if (AgentBasket.IsAgentBasket(anonBasket))
                {
                    var agentSession = await db.ProtocolSessions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.Id == anonBasket!.Id, cancellationToken);
                    if (agentSession != null && AgentBasket.IsOpen(agentSession))
                    {
                        return anonBasket;
                    }

                    anonBasket = await scopedBaskets
                        .Where(AgentBasket.IsOwnBasket)
                        .FirstOrDefaultAsync(b => b.Id == ownCartId, cancellationToken);
                    parsedCookieBasketId = anonBasket?.Id;
                    returnsToOwnCart = anonBasket != null;
                }

                // Never allow an unauthenticated caller OR a different authenticated customer to read, claim,
                // merge, or delete a customer-owned basket via a stale or leaked MerchBasketId cookie.
                // Preserve explicit Draft Order payment link baskets so /checkout/draft/{token} works.
                if (anonBasket?.CustomerId.HasValue == true &&
                    anonBasket.CustomerId != resolvedCustomerId &&
                    !QuotedBasket.IsQuote(anonBasket))
                {
                    rejectedUnauthenticatedOwnedCookie = !resolvedCustomerId.HasValue;
                    anonBasket = null;
                }

                // If the cookie explicitly points to a Draft Order checkout basket, prefer it over any regular member basket
                if (anonBasket != null && QuotedBasket.IsQuote(anonBasket))
                {
                    return anonBasket;
                }

                if (resolvedCustomerId.HasValue && anonBasket != null && (userBasket == null || userBasket.Id != anonBasket.Id))
                {
                    needsMerge = true;
                    return null;
                }

                return userBasket ?? anonBasket;
            });

            readScope.Complete();
        }

        if (rejectedUnauthenticatedOwnedCookie && httpContext != null && !httpContext.Response.HasStarted)
        {
            httpContext.Response.Cookies.Delete(
                basketCookieName,
                StorefrontCookieHelper.BuildDeleteOptions(
                    _settings.Cookies,
                    httpContext,
                    httpOnly: true));
        }

        // The checkout of an agent is only read here. Whoever looks at it must not change what the agent pays; the buyer is
        // linked when they start to pay, see LinkBuyerAsync.
        if (AgentBasket.IsAgentBasket(basket))
        {
            httpContext?.Items[BasketCacheKey] = basket;
            return basket;
        }

        if (needsMerge && userBasket != null && anonBasket != null &&
            await KeepApartAsync(userBasket, anonBasket, cancellationToken) is { } keptBasket)
        {
            basket = keptBasket;
            needsMerge = false;
            if (anonBasket.CustomerId == null && resolvedCustomerId is { } newOwnerId)
            {
                if (!parameters.AreDetailsOfCustomer)
                {
                    await RemoveDetailsOfSomeoneElseAsync(anonBasket, newOwnerId, cancellationToken);
                }

                if (basket.Id != anonBasket.Id)
                {
                    await SetAsideForCustomerAsync(anonBasket, basket, newOwnerId, cancellationToken);
                }
            }

            if (basket.CustomerId == null)
            {
                basket.CustomerId = resolvedCustomerId;
                linkedAnonymousBasketToCustomer = true;
                needsRecalculationAfterMerge = true;
                if (!isGuestOnlyAmbientLookup &&
                    !RecoveredItems.IsFromLink(basket) &&
                    httpContext is { Response.HasStarted: false } &&
                    !await IsAnyBeingPaidAsync([basket.Id], cancellationToken))
                {
                    // The cookie names the one being paid, so later requests look at both again. The customer's newest
                    // basket is the one they go on with.
                    httpContext.Response.Cookies.Append(
                        basketCookieName,
                        userBasket.Id.ToString(),
                        StorefrontCookieHelper.BuildAppendOptions(
                            _settings.Cookies,
                            httpContext,
                            expires: DateTimeOffset.UtcNow.AddDays(30),
                            httpOnly: true));
                }
            }
        }

        // Only acquire a promoted SQLite write scope when an anonymous basket actually needs linking/merging into a member basket.
        var hasAddressesOfGuestBasket = false;
        var isMovedToAnotherCountry = false;
        if (needsMerge && resolvedCustomerId.HasValue && parsedCookieBasketId.HasValue)
        {
            var isWithoutDetails = !parameters.AreDetailsOfCustomer && anonBasket is { CustomerId: null } &&
                await RemoveDetailsOfSomeoneElseAsync(anonBasket, resolvedCustomerId.Value, cancellationToken);
            var mergeSettings = await GetEffectiveSettingsAsync(cancellationToken);
            using var mergeScope = efCoreScopeProvider.CreateScope();
            basket = await mergeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var scopedBaskets = db.Baskets.ApplyStoreScope(storeContext, b => b.StoreId);

                var trackedUserBasket = await scopedBaskets
                    .Where(AgentBasket.IsOwnBasket)
                    .Where(QuotedBasket.IsOrdinary)
                    .OrderByDescending(b => b.DateUpdated)
                    .FirstOrDefaultAsync(b => b.CustomerId == resolvedCustomerId, cancellationToken);
                var trackedAnonBasket = await scopedBaskets
                    .FirstOrDefaultAsync(b => b.Id == parsedCookieBasketId.Value, cancellationToken);

                if (trackedAnonBasket?.CustomerId.HasValue == true &&
                    trackedAnonBasket.CustomerId != resolvedCustomerId &&
                    !QuotedBasket.IsQuote(trackedAnonBasket))
                {
                    trackedAnonBasket = null;
                }

                if (trackedAnonBasket != null && QuotedBasket.IsQuote(trackedAnonBasket))
                {
                    return trackedAnonBasket;
                }

                if (trackedAnonBasket != null && (trackedUserBasket == null || trackedUserBasket.Id != trackedAnonBasket.Id))
                {
                    if (isWithoutDetails)
                    {
                        CopyShopperDetails(anonBasket!, trackedAnonBasket);
                    }

                    if (trackedUserBasket == null)
                    {
                        // No existing user basket, so assign the anonymous basket to the user
                        // and mark for recalculation so tax-exempt status and member/segment price lists apply immediately.
                        trackedAnonBasket.CustomerId = resolvedCustomerId;
                        needsRecalculationAfterMerge = true;
                        linkedAnonymousBasketToCustomer = true;

                        var anonAbandoned = await db.AbandonedCheckouts
                            .FirstOrDefaultAsync(ac => ac.BasketId == trackedAnonBasket.Id, cancellationToken);
                        if (anonAbandoned != null)
                        {
                            anonAbandoned.CustomerId = resolvedCustomerId;
                        }
                    }
                    else
                    {
                        frozenBeforeMerge = RememberFrozenLines(trackedUserBasket, trackedAnonBasket, mergeSettings);
                        MergeAnonymousBasketItems(trackedUserBasket, trackedAnonBasket, keepLarger: RecoveredItems.IsFromLink(trackedAnonBasket));
                        var countryBefore = trackedUserBasket.ShippingAddress.CountryCode;
                        hasAddressesOfGuestBasket = TakeOverShopperDetails(trackedUserBasket, trackedAnonBasket);
                        isMovedToAnotherCountry = !mergeSettings.IsSameCountry(countryBefore, trackedUserBasket.ShippingAddress.CountryCode);
                        await MoveAbandonedCheckoutAsync(db, trackedAnonBasket, trackedUserBasket, cancellationToken);

                        // Remove the anonymous basket from the database
                        db.Baskets.Remove(trackedAnonBasket);
                        needsRecalculationAfterMerge = true;
                        mergedIntoUserBasket = true;
                        linkedAnonymousBasketToCustomer = true;
                    }

                    await db.SaveChangesAsync(cancellationToken);
                }

                return trackedUserBasket ?? trackedAnonBasket;
            }, cancellationToken);

            mergeScope.Complete();
        }

        if (mergedIntoUserBasket && basket != null && httpContext != null && !httpContext.Response.HasStarted)
        {
            httpContext.Response.Cookies.Append(
                StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext),
                basket.Id.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    _settings.Cookies,
                    httpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(30),
                    httpOnly: true));
            await checkoutSessionService.MoveSessionAsync(new MoveCheckoutSessionParameters
            {
                FromBasketId = parsedCookieBasketId!.Value,
                ToBasketId = basket.Id,
                WithAddresses = hasAddressesOfGuestBasket
            }, cancellationToken);
        }

        if (returnsToOwnCart && httpContext is { Response.HasStarted: false })
        {
            httpContext.Response.Cookies.Delete(
                ownCartCookieName,
                StorefrontCookieHelper.BuildDeleteOptions(_settings.Cookies, httpContext, httpOnly: true));
            if (basket?.Id == ownCartId)
            {
                httpContext.Response.Cookies.Append(
                    basketCookieName,
                    ownCartId.ToString(),
                    StorefrontCookieHelper.BuildAppendOptions(
                        _settings.Cookies,
                        httpContext,
                        expires: DateTimeOffset.UtcNow.AddDays(30),
                        httpOnly: true));
            }
        }

        if (basket != null && QuotedBasket.HasLeftoverQuoteLines(basket))
        {
            QuotedBasket.RemoveLeftoverQuote(basket);
            needsRecalculationAfterMerge = true;
        }

        if (basket != null && RecoveredItems.GetSourceBasketIds(basket) is { Count: > 0 } sourceBasketIds)
        {
            foreach (var frozenLine in basket.LineItems.Where(IsFrozenProduct))
            {
                frozenBeforeMerge.TryAdd(frozenLine.Id, frozenLine.Quantity);
            }

            if (await RemovePaidCopiesAsync(basket, sourceBasketIds, cancellationToken))
            {
                needsRecalculationAfterMerge = true;
            }
        }

        // Thaw any expired (or disabled) frozen prices before returning the basket
        if (basket != null &&
            priceFreezerService != null &&
            basket.LineItems.Any(li => li.PriceFrozenAtUtc.HasValue))
        {
            var effectiveSettingsForFreeze = await GetEffectiveSettingsAsync(cancellationToken);
            var thawedCount = await priceFreezerService.ThawPricesAsync(
                new ThawPricesParameters
                {
                    Basket = basket,
                    FreezeDurationMinutes = effectiveSettingsForFreeze.PriceFreezeDurationMinutes,
                    Force = !effectiveSettingsForFreeze.FreezeBasketPrices,
                    RefreshFromCatalog = true
                },
                cancellationToken);

            if (thawedCount > 0)
            {
                needsRecalculationAfterMerge = true;
            }
        }

        if (needsRecalculationAfterMerge && basket != null)
        {
            var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
            var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : effectiveSettings.DefaultShippingCountry ?? "US";

            if (isMovedToAnotherCountry)
            {
                await basketCalculationService.SyncBasketCurrencyToCountryAsync(basket, countryCode, cancellationToken);
                BasketPricingContextHelper.ClearMarket(basket, effectiveSettings.PricesIncludeTax);
                await RefreshBasketLineItemPricesAsync(basket, cancellationToken, forceCountryResolution: true, repriceFrozenLines: true);
            }

            if (!QuotedBasket.IsQuote(basket))
            {
                await RepriceMergedFrozenLinesAsync(basket, frozenBeforeMerge, countryCode, cancellationToken);

                // When an anonymous basket was just linked/merged to an authenticated customer who belongs
                // to customer segments or Umbraco member groups, clear retail frozen unit prices so audience price lists apply.
                if (linkedAnonymousBasketToCustomer &&
                    resolvedCustomerId.HasValue &&
                    basket.LineItems.Any(li => li.FrozenUnitPrice.HasValue))
                {
                    var (customerSegments, memberGroupKeys, memberGroupNames) = await ResolvePricingAudienceAsync(
                        resolvedCustomerId,
                        cancellationToken);
                    if (customerSegments is { Count: > 0 } ||
                        memberGroupKeys is { Count: > 0 } ||
                        memberGroupNames is { Count: > 0 })
                    {
                        foreach (var frozenItem in basket.LineItems.Where(li => li.LineItemType == LineItemType.Product && li.FrozenUnitPrice.HasValue))
                        {
                            frozenItem.FrozenUnitPrice = null;
                            frozenItem.PriceFrozenAtUtc = null;
                        }

                        await RefreshBasketLineItemPricesAsync(basket, cancellationToken);

                        if (effectiveSettings.FreezeBasketPrices && priceFreezerService != null)
                        {
                            foreach (var refreshedItem in basket.LineItems.Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && !li.FrozenUnitPrice.HasValue))
                            {
                                priceFreezerService.FreezePrice(refreshedItem, refreshedItem.Amount);
                            }
                        }
                    }
                    else
                    {
                        await RefreshBasketLineItemPricesAsync(basket, cancellationToken);
                    }
                }
                else
                {
                    await RefreshBasketLineItemPricesAsync(basket, cancellationToken);
                }
            }

            decimal? shippingOfPickup = BasketPickup.GetLocation(basket) == null ? null : 0m;
            await CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = countryCode,
                ShippingAmountOverride = shippingOfPickup
            }, cancellationToken);

            if (checkoutDiscountService != null && !QuotedBasket.IsQuote(basket))
            {
                var refreshResult = shippingOfPickup.HasValue
                    ? await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        basket, countryCode, shippingOfPickup, shippingOfPickup, cancellationToken)
                    : await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(basket, countryCode, cancellationToken);
                basket = refreshResult.ResultObject ?? basket;
            }

            basket.DateUpdated = DateTime.UtcNow;
            var basketId = basket.Id;
            try
            {
                await SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogWarning(ex, "Basket {BasketId} was changed or paid during GetBasket refresh; reloading latest state.", basketId);
                basket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                if (basket == null && new[] { userBasket, anonBasket }.FirstOrDefault(b => b != null && b.Id != basketId) is { } otherBasket)
                {
                    basket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = otherBasket.Id }, cancellationToken);
                }
            }
        }

        if (basket != null && httpContext != null && QuotedBasket.IsQuote(basket))
        {
            await ShowQuoteOfThisBrowserAsync(basket, httpContext, cancellationToken);
        }

        // Cache for subsequent calls within this request
        if (basket != null && httpContext != null)
        {
            httpContext.Items[BasketCacheKey] = basket;
        }

        return basket;
    }

    private async Task<bool> IsMarketingBoxShownAsync(CancellationToken cancellationToken) =>
        _storeSettingsService == null || (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Checkout.ShowMarketingOptIn;

    /// <summary>What the shopper chose about news and offers, or null when they were not asked or did not touch the box.</summary>
    private static bool? GetMarketingChoice(SaveAddressesParameters parameters, bool isBoxShown) =>
        isBoxShown && parameters.HasExplicitMarketingPreference != false ? parameters.AcceptsMarketing : null;

    /// <summary>
    /// A new order takes the choice from the checkout session. A card form has an order as soon as it opens, so a choice that
    /// the shopper makes after that goes to the customer of that order.
    /// </summary>
    private async Task SaveMarketingChoiceOfOrderAsync(Basket basket, bool acceptsMarketing, CancellationToken cancellationToken)
    {
        if (customerService == null)
        {
            return;
        }

        try
        {
            var (customerId, email) = await FindCustomerOfOrderAsync(basket.Id, cancellationToken);

            // An order with an email address that the shopper changed since is replaced by a new one
            if (email == null || (basket.CustomerId != customerId && !EmailAddressMatch.IsSame(email, basket.BillingAddress.Email)))
            {
                return;
            }

            await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
            {
                Email = email,
                AcceptsMarketing = acceptsMarketing,
                UpdateMarketingPreference = true,
                MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
                HonorDoubleOptIn = !QuotedBasket.IsQuote(basket)
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to save the choice about news and offers for basket {BasketId}", basket.Id);
        }
    }

    private async Task<(Guid? Id, string? Email)> FindCustomerOfOrderAsync(Guid basketId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var customer = await scope.ExecuteWithContextAsync(async db => await db.Invoices
            .Where(i => i.BasketId == basketId && !i.IsCancelled && !i.IsDeleted)
            .OrderByDescending(i => i.DateCreated)
            .Join(db.Customers, i => i.CustomerId, c => c.Id, (i, c) => new { c.Id, c.Email })
            .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return (customer?.Id, customer?.Email);
    }

    /// <summary>
    /// Puts the destination that the checkout starts with on the basket.
    /// </summary>
    /// <returns>True when the country changed.</returns>
    private static bool ApplyDestination(Basket basket, InitializeCheckoutParameters parameters, MerchelloSettings settings)
    {
        // Patch ONLY country/region (and email if provided) on existing ShippingAddress
        // so previously saved Name, Company, AddressOne, TownCity, PostalCode, Phone are preserved.
        var shippingCountryChanged = !settings.IsSameCountry(basket.ShippingAddress.CountryCode, parameters.CountryCode);

        basket.ShippingAddress.CountryCode = parameters.CountryCode;
        if (shippingCountryChanged)
        {
            basket.ShippingAddress.Country = null;
            basket.ShippingAddress.CountyState = !string.IsNullOrEmpty(parameters.StateCode)
                ? new CountyState { RegionCode = parameters.StateCode }
                : new CountyState();
        }
        else if (!string.IsNullOrEmpty(parameters.StateCode))
        {
            basket.ShippingAddress.CountyState ??= new CountyState();
            if (!string.Equals(
                    basket.ShippingAddress.CountyState.RegionCode,
                    parameters.StateCode,
                    StringComparison.OrdinalIgnoreCase))
            {
                basket.ShippingAddress.CountyState.Name = null;
                basket.ShippingAddress.CountyState.RegionCode = parameters.StateCode;
            }
        }

        if (parameters.PostalCode != null)
        {
            basket.ShippingAddress.PostalCode = string.IsNullOrWhiteSpace(parameters.PostalCode)
                ? null
                : parameters.PostalCode.Trim();
        }

        if (!string.IsNullOrWhiteSpace(parameters.Email) && !AgentBasket.KeepsEmail(basket, parameters.IsEmailOfMember))
        {
            basket.ShippingAddress.Email = parameters.Email;
        }

        if (string.IsNullOrWhiteSpace(basket.BillingAddress.CountryCode))
        {
            basket.BillingAddress.CountryCode = parameters.CountryCode;
        }

        return shippingCountryChanged;
    }

    /// <inheritdoc />
    public async Task<bool> IsLinkedToBuyerAsync(Basket basket, CancellationToken cancellationToken = default) =>
        basket.CustomerId == await ResolveBuyerOfAgentAsync(basket, cancellationToken);

    /// <inheritdoc />
    public async Task<AgentCheckoutBuyerChange> LinkBuyerAsync(Guid basketId, CancellationToken cancellationToken = default) =>
        await SetBuyerOfAgentAsync(basketId, ResolveBuyerOfAgentAsync, canSaveAsync: null, cancellationToken);

    /// <inheritdoc />
    public async Task<AgentCheckoutBuyerChange> UnlinkBuyerAsync(Guid basketId, CancellationToken cancellationToken = default) =>
        await SetBuyerOfAgentAsync(
            basketId,
            static (_, _) => Task.FromResult<Guid?>(null),
            db => PaymentClaims.HoldOffClaimsAsync(db, basketId, cancellationToken),
            cancellationToken);

    /// <summary>
    /// The customer who is signed in now. With guest checkout only, that counts just for items that need an account.
    /// </summary>
    private async Task<Guid?> ResolveBuyerOfAgentAsync(Basket basket, CancellationToken cancellationToken) =>
        await IsGuestOnlyCheckoutPolicyAsync(cancellationToken) && !await BasketRequiresMemberAccountAsync(basket, cancellationToken)
            ? null
            : await ResolveAuthenticatedCustomerIdAsync(httpContextAccessor.HttpContext, cancellationToken);

    /// <summary>
    /// Gives an agent's basket to a customer, or to nobody, with the prices, tax and discounts that belong to that.
    /// </summary>
    private async Task<AgentCheckoutBuyerChange> SetBuyerOfAgentAsync(
        Guid basketId,
        Func<Basket, CancellationToken, Task<Guid?>> resolveCustomerIdAsync,
        Func<MerchelloDbContext, Task<bool>>? canSaveAsync,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var basket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
            if (basket == null || !AgentBasket.IsAgentBasket(basket))
            {
                return new AgentCheckoutBuyerChange(basket, IsChanged: false, IsTotalChanged: false);
            }

            var customerId = await resolveCustomerIdAsync(basket, cancellationToken);
            if (basket.CustomerId == customerId)
            {
                return new AgentCheckoutBuyerChange(basket, IsChanged: false, IsTotalChanged: false);
            }

            var previousTotal = basket.Total;
            basket.CustomerId = customerId;
            basket = await RepriceForCustomerAsync(basket, cancellationToken);
            basket.DateUpdated = DateTime.UtcNow;
            try
            {
                if (await SaveBasketAsync(basket, canSaveAsync, cancellationToken))
                {
                    return new AgentCheckoutBuyerChange(basket, IsChanged: true, IsTotalChanged: basket.Total != previousTotal);
                }

                var stored = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                return new AgentCheckoutBuyerChange(stored, IsChanged: false, IsTotalChanged: false);
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                logger.LogDebug("Basket {BasketId} changed while its customer was being set (attempt {Attempt}).", basketId, attempt);
            }
        }
    }

    private async Task<Basket> RepriceForCustomerAsync(Basket basket, CancellationToken cancellationToken)
    {
        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode)
            ? basket.ShippingAddress.CountryCode
            : settings.DefaultShippingCountry ?? Constants.FallbackCountryCode;

        // A frozen price may be the special price of the previous customer
        var products = basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ToList();
        foreach (var product in products)
        {
            product.FrozenUnitPrice = null;
            product.PriceFrozenAtUtc = null;
        }

        await RefreshBasketLineItemPricesAsync(basket, cancellationToken);
        if (settings.FreezeBasketPrices && priceFreezerService != null)
        {
            foreach (var product in products.Where(li => li.ProductId.HasValue && !li.FrozenUnitPrice.HasValue))
            {
                priceFreezerService.FreezePrice(product, product.Amount);
            }
        }

        var (rawShipping, rawTaxableShipping) = GetStoredRawShippingOverrides(basket);
        await CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode,
            RegionCode = basket.ShippingAddress.CountyState?.RegionCode,
            ShippingAmountOverride = rawShipping,
            TaxableShippingAmountOverride = rawTaxableShipping
        }, cancellationToken);
        if (checkoutDiscountService == null)
        {
            return basket;
        }

        var refreshed = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
            basket,
            countryCode,
            rawShipping,
            rawTaxableShipping,
            cancellationToken);
        return refreshed.ResultObject ?? basket;
    }

    /// <summary>
    /// Two browsers can have the same quote open, for example through a recovery link, and each has its own address and
    /// payment method. The basket holds what the last one saved, so this works it out for the browser that asks. That
    /// browser then sees, and is charged for, its own order. Only the request sees it: nothing is saved here.
    /// </summary>
    private async Task ShowQuoteOfThisBrowserAsync(Basket quote, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var session = await checkoutSessionService.GetSessionAsync(quote.Id, cancellationToken);
        if (session == null)
        {
            return;
        }

        var isOutOfDate = QuoteBuyer.UseIn(quote, session);
        if (!QuoteBuyer.IsIn(session) &&
            !httpContext.Response.HasStarted &&
            (QuoteBuyer.HasContent(quote.BillingAddress) || QuoteBuyer.HasContent(quote.ShippingAddress)))
        {
            // From here on this browser has the addresses it is shown, whatever another one does with the quote
            await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
            {
                BasketId = quote.Id,
                Billing = quote.BillingAddress,
                Shipping = quote.ShippingAddress,
                SameAsBilling = QuoteBuyer.AreSame(quote.BillingAddress, quote.ShippingAddress),
                PreserveExistingMarketingPreference = true
            }, cancellationToken);
        }

        if (isOutOfDate)
        {
            await CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = quote,
                CountryCode = quote.ShippingAddress.CountryCode,
                RegionCode = quote.ShippingAddress.CountyState?.RegionCode,
                ShippingAmountOverride = QuotedBasket.GetShippingAmount(quote)
            }, cancellationToken);
        }
    }

    private async Task<bool> BasketExistsAsync(Guid? basketId, CancellationToken cancellationToken)
    {
        if (basketId is not { } id)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.Baskets
                .ApplyStoreScope(storeContext, b => b.StoreId)
                .AnyAsync(b => b.Id == id, cancellationToken));
        scope.Complete();
        return exists;
    }

    /// <summary>
    /// What the shopper took out of either basket stays out, also when a rule had added it to the other one.
    /// </summary>
    private static void MergeDeclinedAutoAdds(Basket target, Basket source)
    {
        var declined = DeclinedAutoAdds.Load(target, DeclinedAutoAdds.Read(source));
        foreach (var lineItem in target.LineItems
                     .Where(li => AutoAddedUnits.IsAutoAdded(li) && li.ProductId is { } id && declined.HasProduct(id))
                     .ToList())
        {
            var shopperUnits = AutoAddedUnits.CountShopperUnits(lineItem);
            if (shopperUnits > 0)
            {
                lineItem.Quantity = shopperUnits;
                AutoAddedUnits.Unmark(lineItem);
            }
            else
            {
                target.LineItems.Remove(lineItem);
            }
        }

        declined.Save(target);
    }

    private static bool IsSameCustomItem(LineItem left, LineItem right) =>
        left.LineItemType == right.LineItemType &&
        left.Amount == right.Amount &&
        string.Equals(left.Sku, right.Sku, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
        string.Equals(
            CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(left.CustomPropertiesJson),
            CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(right.CustomPropertiesJson),
            StringComparison.Ordinal);

    /// <summary>
    /// Re-links or retires the abandoned checkout of a basket that is about to be removed after a merge.
    /// </summary>
    private static async Task MoveAbandonedCheckoutAsync(
        MerchelloDbContext db,
        Basket removedBasket,
        Basket remainingBasket,
        CancellationToken cancellationToken)
    {
        var abandoned = await db.AbandonedCheckouts
            .FirstOrDefaultAsync(ac => ac.BasketId == removedBasket.Id, cancellationToken);
        if (abandoned == null)
        {
            return;
        }

        if (!IsOpen(abandoned))
        {
            abandoned.BasketId = null;
            return;
        }

        // A basket has one checkout. The one whose recovery link the shopper used stays, so that link goes on working.
        var current = await db.AbandonedCheckouts
            .FirstOrDefaultAsync(ac => ac.BasketId == remainingBasket.Id, cancellationToken);
        if (current != null &&
            IsOpen(current) &&
            (abandoned.Status != AbandonedCheckoutStatus.Recovered || current.Status == AbandonedCheckoutStatus.Recovered))
        {
            Retire(abandoned);
            return;
        }

        if (current != null)
        {
            Retire(current);
            await db.SaveChangesAsync(cancellationToken); // Frees the unique basket id first
        }

        abandoned.BasketId = remainingBasket.Id;
        abandoned.CustomerId = remainingBasket.CustomerId;
        abandoned.LastActivityUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// Reminders of a basket go to the address that somebody else typed, with what the customer puts in it from now on. So
    /// that checkout ends here, and the customer's own starts when they go on. One that was recovered stays: its reminder did
    /// its work.
    /// </summary>
    private async Task EndAbandonedCheckoutOfSomeoneElseAsync(Guid basketId, string? ownEmail, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var checkout = await db.AbandonedCheckouts.FirstOrDefaultAsync(ac => ac.BasketId == basketId, cancellationToken);
            if (checkout == null || !IsOpen(checkout) || DetailsOwner.IsSameEmail(checkout.Email, ownEmail))
            {
                return 0;
            }

            if (checkout.Status == AbandonedCheckoutStatus.Recovered && !string.IsNullOrWhiteSpace(ownEmail))
            {
                checkout.Email = ownEmail.Trim();
            }
            else
            {
                Retire(checkout);
            }

            return await db.SaveChangesAsync(cancellationToken);
        });
        scope.Complete();
    }

    private static bool IsOpen(AbandonedCheckout checkout) =>
        checkout.Status is not (AbandonedCheckoutStatus.Converted or AbandonedCheckoutStatus.Expired);

    private static void Retire(AbandonedCheckout checkout)
    {
        checkout.BasketId = null;
        if (IsOpen(checkout))
        {
            checkout.Status = AbandonedCheckoutStatus.Expired;
            checkout.DateExpired = DateTime.UtcNow;
            checkout.RecoveryToken = null;
            checkout.RecoveryTokenExpiresUtc = null;
        }
    }

    /// <param name="userBasket">The basket that stays.</param>
    /// <param name="anonBasket">The basket whose items it gets.</param>
    /// <param name="keepLarger">
    /// Where both baskets hold the same item, keep the larger quantity instead of adding both up. Then merging the same
    /// basket twice changes nothing.
    /// </param>
    private static void MergeAnonymousBasketItems(Basket userBasket, Basket anonBasket, bool keepLarger = false)
    {
        var itemsBefore = userBasket.LineItems.ToList();
        var unitsBefore = RecoveredItems.TakeSnapshot(userBasket);
        var handledIds = new HashSet<Guid>();
        var mergedProductMap = new Dictionary<Guid, LineItem>();

        // 1. Merge product line items (only when ProductId, SKU, and AddonSelectionSignature match)
        var anonProducts = anonBasket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue)
            .ToList();

        foreach (var anonProduct in anonProducts)
        {
            handledIds.Add(anonProduct.Id);
            var anonAddons = anonBasket.LineItems
                .Where(li => li.IsAddonLinkedToParent(anonProduct))
                .ToList();
            foreach (var addon in anonAddons)
            {
                handledIds.Add(addon.Id);
            }

            var anonSignature = anonProduct.GetAddonSelectionSignature() ?? string.Empty;
            var anonCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(anonProduct.CustomPropertiesJson);
            var anonSellingPlanKey = anonProduct.GetSellingPlanMergeKey();
            var existingProduct = userBasket.LineItems.FirstOrDefault(li =>
                li.LineItemType == LineItemType.Product &&
                li.ProductId.HasValue &&
                li.ProductId == anonProduct.ProductId &&
                string.Equals(li.Sku, anonProduct.Sku, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(li.GetAddonSelectionSignature() ?? string.Empty, anonSignature, StringComparison.Ordinal) &&
                string.Equals(
                    CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(li.CustomPropertiesJson),
                    anonCustomHash,
                    StringComparison.Ordinal) &&
                string.Equals(li.GetSellingPlanMergeKey(), anonSellingPlanKey, StringComparison.Ordinal));

            if (existingProduct != null)
            {
                mergedProductMap[anonProduct.Id] = existingProduct;
                AutoAddedUnits.Merge(existingProduct, anonProduct, keepLarger);

                foreach (var anonAddon in anonAddons)
                {
                    var existingAddon = userBasket.LineItems.FirstOrDefault(li =>
                        li.IsAddonLinkedToParent(existingProduct) &&
                        string.Equals(li.Sku, anonAddon.Sku, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(li.Name, anonAddon.Name, StringComparison.OrdinalIgnoreCase));

                    if (existingAddon != null)
                    {
                        existingAddon.Quantity = (int)Math.Clamp(
                            keepLarger
                                ? Math.Max(existingAddon.Quantity, anonAddon.Quantity)
                                : (long)existingAddon.Quantity + anonAddon.Quantity,
                            1L,
                            Constants.Basket.MaxLineItemQuantity);
                    }
                    else
                    {
                        anonAddon.Quantity = Math.Clamp(anonAddon.Quantity, 1, Constants.Basket.MaxLineItemQuantity);
                        anonAddon.SetParentLineItemId(existingProduct.Id);
                        anonAddon.DependantLineItemSku = existingProduct.Sku;
                        userBasket.LineItems.Add(anonAddon);
                    }
                }
            }
            else
            {
                anonProduct.Quantity = Math.Clamp(anonProduct.Quantity, 1, Constants.Basket.MaxLineItemQuantity);
                userBasket.LineItems.Add(anonProduct);
                foreach (var anonAddon in anonAddons)
                {
                    anonAddon.Quantity = Math.Clamp(anonAddon.Quantity, 1, Constants.Basket.MaxLineItemQuantity);
                    userBasket.LineItems.Add(anonAddon);
                }
            }
        }

        // 2. Copy non-product, non-discount items (Custom items and any orphaned Addons) without merging on null ProductId
        foreach (var anonItem in anonBasket.LineItems)
        {
            if (handledIds.Contains(anonItem.Id))
            {
                continue;
            }

            if (keepLarger && itemsBefore.FirstOrDefault(li => IsSameCustomItem(li, anonItem)) is { } sameItem)
            {
                mergedProductMap[anonItem.Id] = sameItem;
                sameItem.Quantity = Math.Max(sameItem.Quantity, anonItem.Quantity);
                continue;
            }

            if (anonItem.LineItemType == LineItemType.Discount)
            {
                // Preserve Google Auto Discounts and manual/custom non-promotional discounts (M12),
                // remapping their parent reference if the linked product merged into an existing user line.
                var isGoogleAuto = anonItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsGoogleAutoDiscount, out var gadObj) &&
                    bool.TryParse(gadObj.UnwrapJsonElement()?.ToString(), out var isGad) && isGad;
                var hasDiscountId = anonItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId);

                if (isGoogleAuto || !hasDiscountId)
                {
                    var parentId = anonItem.GetParentLineItemId();
                    if (parentId.HasValue && mergedProductMap.TryGetValue(parentId.Value, out var mergedTarget))
                    {
                        anonItem.SetParentLineItemId(mergedTarget.Id);
                        anonItem.DependantLineItemSku = mergedTarget.Sku;
                    }

                    var duplicateGoogle = isGoogleAuto && userBasket.LineItems.Any(li =>
                        li.LineItemType == LineItemType.Discount &&
                        li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsGoogleAutoDiscount, out var exGadObj) &&
                        bool.TryParse(exGadObj.UnwrapJsonElement()?.ToString(), out var exGad) && exGad &&
                        (li.GetParentLineItemId() == anonItem.GetParentLineItemId() ||
                         (!string.IsNullOrWhiteSpace(li.DependantLineItemSku) &&
                          string.Equals(li.DependantLineItemSku, anonItem.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))));

                    if (!duplicateGoogle)
                    {
                        userBasket.LineItems.Add(anonItem);
                    }

                    continue;
                }

                // Preserve persisted discount codes so RefreshPromotionalDiscountsAsync can revalidate them;
                // drop stale automatic or duplicate discount lines.
                if (anonItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var codeObj) &&
                    !string.IsNullOrWhiteSpace(codeObj.UnwrapJsonElement()?.ToString()) &&
                    anonItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj))
                {
                    var discountIdStr = discountIdObj.UnwrapJsonElement()?.ToString();
                    var alreadyHasCode = userBasket.LineItems.Any(li =>
                        li.LineItemType == LineItemType.Discount &&
                        li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var existingId) &&
                        string.Equals(existingId.UnwrapJsonElement()?.ToString(), discountIdStr, StringComparison.OrdinalIgnoreCase));

                    if (!alreadyHasCode)
                    {
                        userBasket.LineItems.Add(anonItem);
                    }
                }

                continue;
            }

            userBasket.LineItems.Add(anonItem);
        }

        MergeDeclinedAutoAdds(userBasket, anonBasket);
        RecoveredItems.CarryOver(userBasket, anonBasket, unitsBefore, mergedProductMap);

        // Preserve marketing attribution from the anonymous browsing session when logging in
        MergeBasketAttribution(userBasket, anonBasket);
    }

    private static void MergeBasketAttribution(Basket target, Basket source)
    {
        var sourceHasCampaign =
            !string.IsNullOrWhiteSpace(source.UtmSource) ||
            !string.IsNullOrWhiteSpace(source.UtmMedium) ||
            !string.IsNullOrWhiteSpace(source.UtmCampaign) ||
            !string.IsNullOrWhiteSpace(source.UtmTerm) ||
            !string.IsNullOrWhiteSpace(source.UtmContent) ||
            !string.IsNullOrWhiteSpace(source.ClickId);

        if (sourceHasCampaign)
        {
            var targetHasCampaignBefore =
                !string.IsNullOrWhiteSpace(target.UtmSource) ||
                !string.IsNullOrWhiteSpace(target.UtmMedium) ||
                !string.IsNullOrWhiteSpace(target.UtmCampaign) ||
                !string.IsNullOrWhiteSpace(target.UtmTerm) ||
                !string.IsNullOrWhiteSpace(target.UtmContent) ||
                !string.IsNullOrWhiteSpace(target.ClickId);

            target.UtmSource = source.UtmSource;
            target.UtmMedium = source.UtmMedium;
            target.UtmCampaign = source.UtmCampaign;
            target.UtmTerm = source.UtmTerm;
            target.UtmContent = source.UtmContent;
            target.ClickId = source.ClickId;
            // Match OrderAttributionService.MergeAttribution: never mix a previous campaign's ReferringSite with a new campaign's UTMs.
            target.ReferringSite = !string.IsNullOrWhiteSpace(source.ReferringSite)
                ? source.ReferringSite
                : (targetHasCampaignBefore ? null : target.ReferringSite);
            if (!string.IsNullOrWhiteSpace(source.LandingPage))
            {
                target.LandingPage = source.LandingPage;
            }
            return;
        }

        var targetHasCampaign =
            !string.IsNullOrWhiteSpace(target.UtmSource) ||
            !string.IsNullOrWhiteSpace(target.UtmMedium) ||
            !string.IsNullOrWhiteSpace(target.UtmCampaign) ||
            !string.IsNullOrWhiteSpace(target.UtmTerm) ||
            !string.IsNullOrWhiteSpace(target.UtmContent) ||
            !string.IsNullOrWhiteSpace(target.ClickId);

        if (!targetHasCampaign && string.IsNullOrWhiteSpace(target.ReferringSite) && !string.IsNullOrWhiteSpace(source.ReferringSite))
        {
            target.ReferringSite = source.ReferringSite;
        }

        if (string.IsNullOrWhiteSpace(target.LandingPage) && !string.IsNullOrWhiteSpace(source.LandingPage))
        {
            target.LandingPage = source.LandingPage;
        }
    }

    /// <summary>
    /// Add item to basket with automatic basket retrieval/creation
    /// </summary>
    /// <param name="parameters"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task AddToBasket(AddToBasketParameters parameters, CancellationToken cancellationToken = default)
    {
        if (parameters.ItemToAdd == null) return;

        if (parameters.ItemToAdd.Quantity <= 0 || parameters.ItemToAdd.Quantity > Constants.Basket.MaxLineItemQuantity)
        {
            var invalidBasket = await GetBasket(new GetBasketParameters { CustomerId = parameters.CustomerId }, cancellationToken);
            if (invalidBasket != null)
            {
                invalidBasket.Errors.Add(new BasketError
                {
                    Message = parameters.ItemToAdd.Quantity <= 0
                        ? "Quantity is less than or equal to zero"
                        : $"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}",
                    RelatedLineItemId = parameters.ItemToAdd.Id
                });
                if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = invalidBasket;
            }
            return;
        }

        await BundleDigitalParts.MarkAsync(efCoreScopeProvider, [parameters.ItemToAdd], cancellationToken);

        // 1. Resolve authenticated customer and get existing basket info (may be from session with stale ConcurrencyStamp).
        // Under GuestCheckoutPolicy.GuestOnly, avoid binding physical baskets to an ambient host-site Umbraco member;
        // digital and subscription items still bind to the authenticated member.
        Guid? effectiveCustomerId = parameters.CustomerId;
        if (!effectiveCustomerId.HasValue)
        {
            var isGuestOnlyAdd = await IsGuestOnlyCheckoutPolicyAsync(cancellationToken);
            if (!isGuestOnlyAdd || await LineItemRequiresMemberAccountAsync(parameters.ItemToAdd, cancellationToken))
            {
                effectiveCustomerId = await ResolveAuthenticatedCustomerIdAsync(httpContextAccessor.HttpContext, cancellationToken);
            }
        }
        var existingBasket = await GetBasket(new GetBasketParameters { CustomerId = effectiveCustomerId }, cancellationToken);
        if (RefuseChangeToQuote(existingBasket, parameters.ItemToAdd.Id))
        {
            return;
        }

        var existingBasketId = existingBasket?.Id;

        Basket? basket = null;
        var isNewBasket = false;
        Products.Models.Product? addedProduct = null;
        var addedQuantity = parameters.ItemToAdd.Quantity;

        const int maxRetries = 3;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            isNewBasket = false;
            addedProduct = null;

            try
            {
                // Phase 1 (scope): Load fresh basket from DB
                if (existingBasketId.HasValue)
                {
                    using var loadScope = efCoreScopeProvider.CreateScope();
                    basket = await loadScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == existingBasketId.Value, cancellationToken));
                    loadScope.Complete();
                }
                else
                {
                    basket = null;
                }

                var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
                if (basket == null)
                {
                    isNewBasket = true;
                    var (initialCurrency, initialSymbol) = await ResolveInitialBasketCurrencyAsync(
                        effectiveSettings,
                        cancellationToken);
                    basket = basketFactory.Create(
                        effectiveCustomerId,
                        initialCurrency,
                        initialSymbol);
                }

                await UseShopperCountryAsync(basket, cancellationToken);

                // Phase 2 (no scope): Run validation, cancelable notification, calculation, and discounts outside DB transaction
                var fallbackCountryCode = effectiveSettings.DefaultShippingCountry ?? "US";
                var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode)
                    ? basket.ShippingAddress.CountryCode
                    : fallbackCountryCode;

                if (parameters.ItemToAdd.ProductId.HasValue)
                {
                    addedProduct = await productService.GetProduct(
                        new Products.Services.Parameters.GetProductParameters
                        {
                            ProductId = parameters.ItemToAdd.ProductId.Value,
                            IncludeProductRoot = true,
                            NoTracking = true
                        },
                        cancellationToken);

                    if (addedProduct != null)
                    {
                        if (addedProduct.ProductRoot != null && !addedProduct.ProductRoot.IsCurrentlyPublished())
                        {
                            basket.Errors.Add(new BasketError
                            {
                                Message = "This product is not currently available for purchase",
                                RelatedLineItemId = parameters.ItemToAdd.Id
                            });
                            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                            return;
                        }

                        if (!await IsProductAllowedInActiveStoreAsync(addedProduct.ProductRootId, cancellationToken))
                        {
                            basket.Errors.Add(new BasketError
                            {
                                Message = "This product is not available in this store",
                                RelatedLineItemId = parameters.ItemToAdd.Id
                            });
                            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                            return;
                        }
                    }
                    else if (productAdapter != null)
                    {
                        var snapshot = await productAdapter.GetProductSnapshotAsync(parameters.ItemToAdd.ProductId.Value, cancellationToken);
                        if (snapshot != null && !snapshot.IsAvailableForPurchase)
                        {
                            basket.Errors.Add(new BasketError
                            {
                                Message = "This product is not currently available for purchase",
                                RelatedLineItemId = parameters.ItemToAdd.Id
                            });
                            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                            return;
                        }
                    }
                }

                // Clone ItemToAdd per attempt because LineItemService.AddLineItem mutates Quantity and Id
                // when merging with an existing line item — reusing the mutated instance on retry would compound quantity.
                var itemForAttempt = lineItemFactory.CloneForBasketAdd(parameters.ItemToAdd, addedQuantity);

                if (itemForAttempt.LineItemType == LineItemType.Product && itemForAttempt.ProductId.HasValue)
                {
                    await ApplyResolvedUnitPriceAsync(basket, itemForAttempt, addedProduct, countryCode, cancellationToken);
                }

                if (addedProduct != null)
                {
                    var addingNotification = new BasketItemAddingNotification(basket, itemForAttempt, addedProduct, addedQuantity);
                    if (await notificationPublisher.PublishCancelableAsync(addingNotification, cancellationToken))
                    {
                        basket.Errors.Add(new BasketError
                        {
                            Message = addingNotification.CancelReason ?? "Add to basket cancelled by notification handler",
                            RelatedLineItemId = itemForAttempt.Id
                        });
                        if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                        return;
                    }
                }

                var incomingCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(itemForAttempt.CustomPropertiesJson);
                var incomingAddonSig = itemForAttempt.GetAddonSelectionSignature() ?? string.Empty;
                var incomingSellingPlanKey = itemForAttempt.GetSellingPlanMergeKey();
                var existingMatchingLine = basket.LineItems.FirstOrDefault(li =>
                    li.LineItemType == itemForAttempt.LineItemType &&
                    string.Equals(li.Sku, itemForAttempt.Sku, StringComparison.Ordinal) &&
                    string.Equals(li.GetAddonSelectionSignature() ?? string.Empty, incomingAddonSig, StringComparison.Ordinal) &&
                    string.Equals(CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(li.CustomPropertiesJson), incomingCustomHash, StringComparison.Ordinal) &&
                    string.Equals(li.GetSellingPlanMergeKey(), incomingSellingPlanKey, StringComparison.Ordinal));
                var wasAlreadyFrozen = existingMatchingLine?.FrozenUnitPrice.HasValue == true;

                basket.Errors = lineItemService.AddLineItem(basket.LineItems, itemForAttempt)
                    .Select(x => new BasketError { Message = x, RelatedLineItemId = itemForAttempt.Id })
                    .ToList();

                if (basket.Errors.Count > 0)
                {
                    if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                    return;
                }

                var targetLineItem = basket.LineItems.FirstOrDefault(li => li.Id == itemForAttempt.Id) ?? itemForAttempt;
                if (targetLineItem.LineItemType == LineItemType.Product &&
                    targetLineItem.ProductId.HasValue &&
                    !wasAlreadyFrozen)
                {
                    if (targetLineItem.Quantity > addedQuantity)
                    {
                        if (addedProduct != null)
                        {
                            targetLineItem.Amount = addedProduct.GetEffectiveSalePricing().EffectivePrice;
                        }
                        await ApplyResolvedUnitPriceAsync(
                            basket,
                            targetLineItem,
                            addedProduct,
                            countryCode,
                            cancellationToken,
                            isRefresh: true);
                    }

                    if (effectiveSettings.FreezeBasketPrices &&
                        priceFreezerService != null &&
                        !targetLineItem.FrozenUnitPrice.HasValue)
                    {
                        priceFreezerService.FreezePrice(targetLineItem, targetLineItem.Amount);
                    }
                }
                else if (wasAlreadyFrozen)
                {
                    await RepriceFrozenLineForQuantityAsync(
                        basket,
                        targetLineItem,
                        existingMatchingLine!.Quantity,
                        addedProduct,
                        countryCode,
                        cancellationToken);
                }

                await CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = countryCode }, cancellationToken);

                if (checkoutDiscountService != null)
                {
                    await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        basket,
                        countryCode,
                        cancellationToken);
                }

                basket.DateUpdated = DateTime.UtcNow;

                // Phase 3 (scope): Persist basket with optimistic concurrency
                {
                    using var saveScope = efCoreScopeProvider.CreateScope();
                    await saveScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        if (isNewBasket)
                        {
                            basket.StoreId ??= storeContext?.GetStampStoreId();
                            await AddNewBasketAsync(db, basket, cancellationToken);
                            return true;
                        }

                        db.Baskets.Update(basket);
                        basket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    saveScope.Complete();
                }

                break; // Success, exit retry loop
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(ex, "Basket {BasketId} was modified concurrently during AddToBasket (attempt {Attempt}). Retrying.",
                        existingBasketId, attempt + 1);
                    continue;
                }

                logger.LogError(ex, "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in AddToBasket.",
                    existingBasketId, maxRetries);
                throw;
            }
        }

        // Phase 4 (after commit): Publish notifications, clear stale shipping quotes, set cookie & cache
        if (basket != null)
        {
            await ClearSessionShippingQuotesAsync(basket.Id, cancellationToken);

            if (isNewBasket)
            {
                await notificationPublisher.PublishAsync(
                    new BasketCreatedNotification(basket),
                    cancellationToken);
            }

            if (addedProduct != null)
            {
                await notificationPublisher.PublishAsync(
                    new BasketItemAddedNotification(basket, parameters.ItemToAdd, addedProduct, addedQuantity),
                    cancellationToken);
            }

            if (!isNewBasket && abandonedCheckoutService != null)
            {
                await abandonedCheckoutService.TrackCheckoutActivityAsync(basket.Id, cancellationToken);
            }
        }

        // 5. If it's a new basket and for a guest user, update the cookie
        if (isNewBasket && !effectiveCustomerId.HasValue && basket != null)
        {
            var httpContext = httpContextAccessor.HttpContext;
            httpContext?.Response.Cookies.Append(
                StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext),
                basket.Id.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    _settings.Cookies,
                    httpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(30),
                    httpOnly: true));
        }

        // 6. Update the basket stored in the session for immediate reflection on the UI
        if (basket != null)
        {
            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
        }
    }

    /// <summary>
    /// Refuses to change the items of a quote, with a message for the shopper on the basket of this request.
    /// </summary>
    private bool RefuseChangeToQuote(Basket? basket, Guid lineItemId)
    {
        if (!QuotedBasket.IsQuote(basket))
        {
            return false;
        }

        basket!.Errors.Add(new BasketError { Message = QuotedBasket.LockedMessage, RelatedLineItemId = lineItemId });
        if (httpContextAccessor.HttpContext != null)
        {
            httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<AddProductWithAddonsResult> AddProductWithAddonsAsync(
        AddProductWithAddonsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (parameters.Quantity <= 0)
        {
            return AddProductWithAddonsResult.Failed("Quantity must be greater than zero");
        }

        if (parameters.Quantity > Constants.Basket.MaxLineItemQuantity)
        {
            return AddProductWithAddonsResult.Failed($"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}");
        }

        if (QuotedBasket.IsQuote(await GetBasket(new GetBasketParameters { CustomerId = parameters.CustomerId }, cancellationToken)))
        {
            return AddProductWithAddonsResult.Failed(QuotedBasket.LockedMessage);
        }

        // Get the product (variant) with ProductRoot - ProductOptions is JSON so automatically loaded with ProductRoot
        var product = await productService.GetProduct(new Products.Services.Parameters.GetProductParameters
        {
            ProductId = parameters.ProductId,
            IncludeProductRoot = true, // ProductOptions (JSON column) loads with ProductRoot for display name extraction
            IncludeCollections = true,
            IncludeProductFilters = true,
            IncludeTaxGroup = true,
            NoTracking = true
        }, cancellationToken);

        if (product == null)
        {
            return AddProductWithAddonsResult.Failed("Product not found");
        }

        if (product.ProductRoot != null && !product.ProductRoot.IsCurrentlyPublished())
        {
            return AddProductWithAddonsResult.Failed("This product is not currently available for purchase");
        }

        if (!await IsProductAllowedInActiveStoreAsync(product.ProductRootId, cancellationToken))
        {
            return AddProductWithAddonsResult.Failed("This product is not available in this store");
        }

        // Check if product is available for purchase
        // Note: Stock validation happens at order submission time via IInventoryService.
        // The AvailableForPurchase flag reflects current stock availability status.
        if (!product.AvailableForPurchase)
        {
            return AddProductWithAddonsResult.Failed("This product is currently out of stock");
        }

        var nonVariantOptions = product.ProductRoot?.ProductOptions
            .Where(po => !po.IsVariant)
            .ToList() ?? [];
        var addonOptions = nonVariantOptions
            .Where(po => po.InputType == Merchello.Core.Products.Models.OptionInputType.Select)
            .ToList();
        var customInputOptions = nonVariantOptions
            .Where(po => po.InputType != Merchello.Core.Products.Models.OptionInputType.Select)
            .ToList();

        var (normalizedAddons, addonValidationError) = ValidateAddonSelections(addonOptions, parameters.Addons);
        if (!string.IsNullOrWhiteSpace(addonValidationError))
        {
            return AddProductWithAddonsResult.Failed(addonValidationError);
        }

        var (canonicalCustomProps, customPropsError) = await ValidateCustomInputOptionsAsync(
            customInputOptions, parameters.CustomProperties, cancellationToken);
        if (!string.IsNullOrWhiteSpace(customPropsError))
        {
            return AddProductWithAddonsResult.Failed(customPropsError);
        }

        ResolvedProductSellingPlan? resolvedSellingPlan = null;
        if (sellingPlanService != null)
        {
            resolvedSellingPlan = await sellingPlanService.ResolveSellingPlanForProductAsync(
                product.ProductRootId,
                parameters.SellingPlanId,
                product.ProductRoot,
                cancellationToken);
            if (!resolvedSellingPlan.IsValid)
            {
                return AddProductWithAddonsResult.Failed(
                    resolvedSellingPlan.ErrorMessage ?? "The selected subscription plan is not available for this product.");
            }
        }
        else if (parameters.SellingPlanId.HasValue && parameters.SellingPlanId.Value != Guid.Empty)
        {
            return AddProductWithAddonsResult.Failed("Subscription selling plans are not available.");
        }

        // Create the main product line item
        var productLineItem = CreateLineItem(product, parameters.Quantity);
        var addonSelectionSignature = BuildAddonSelectionSignature(normalizedAddons);
        if (!string.IsNullOrEmpty(addonSelectionSignature))
        {
            productLineItem.ExtendedData[Constants.ExtendedDataKeys.AddonSelectionSignature] = addonSelectionSignature;
        }

        if (canonicalCustomProps != null)
        {
            productLineItem.CustomPropertiesJson = canonicalCustomProps;
            var customHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(canonicalCustomProps);
            if (!string.IsNullOrEmpty(customHash))
            {
                productLineItem.ExtendedData[Constants.ExtendedDataKeys.CustomPropertiesHash] = customHash;
            }
        }

        if (resolvedSellingPlan != null)
        {
            productLineItem.ApplyResolvedSellingPlanMetadata(resolvedSellingPlan);
        }
        else if (product.ProductRoot?.IsSubscriptionProduct == true)
        {
            productLineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
            if (product.ProductRoot.SubscriptionBillingInterval.HasValue)
            {
                productLineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] =
                    product.ProductRoot.SubscriptionBillingInterval.Value.ToString();
            }
            productLineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] =
                product.ProductRoot.SubscriptionBillingIntervalCount ?? 1;
            productLineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTrialDays] =
                product.ProductRoot.SubscriptionTrialDays ?? 0;
        }

        // Validate merged quantity before mutating the basket (uses long arithmetic to prevent int overflow)
        var expectedCustomHash = CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(productLineItem.CustomPropertiesJson);
        var expectedSellingPlanKey = productLineItem.GetSellingPlanMergeKey();
        var existingBasketBeforeAdd = await GetBasket(
            new GetBasketParameters { CustomerId = parameters.CustomerId },
            cancellationToken);
        if (existingBasketBeforeAdd != null)
        {
            var existingMatchingLine = existingBasketBeforeAdd.LineItems.FirstOrDefault(li =>
                li.LineItemType == LineItemType.Product &&
                string.Equals(li.Sku, productLineItem.Sku, StringComparison.Ordinal) &&
                string.Equals(
                    li.GetAddonSelectionSignature() ?? string.Empty,
                    addonSelectionSignature ?? string.Empty,
                    StringComparison.Ordinal) &&
                string.Equals(
                    CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(li.CustomPropertiesJson),
                    expectedCustomHash,
                    StringComparison.Ordinal) &&
                string.Equals(
                    li.GetSellingPlanMergeKey(),
                    expectedSellingPlanKey,
                    StringComparison.Ordinal));

            if (existingMatchingLine != null &&
                (long)existingMatchingLine.Quantity + parameters.Quantity > Constants.Basket.MaxLineItemQuantity)
            {
                return AddProductWithAddonsResult.Failed($"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}");
            }
        }

        // Add main product to basket
        await AddToBasket(new AddToBasketParameters
        {
            ItemToAdd = productLineItem,
            CustomerId = parameters.CustomerId
        }, cancellationToken);

        // Resolve the persisted parent line item that now exists in the basket.
        // This matters when a matching line merges, because the merged line keeps the existing ID.
        var basketAfterProductAdd = await GetBasket(
            new GetBasketParameters { CustomerId = parameters.CustomerId },
            cancellationToken);
        if (basketAfterProductAdd == null)
        {
            return AddProductWithAddonsResult.Failed("Failed to retrieve basket after adding product");
        }

        var lineAddError = basketAfterProductAdd.Errors.FirstOrDefault(e => e.RelatedLineItemId == productLineItem.Id);
        if (lineAddError != null)
        {
            return AddProductWithAddonsResult.Failed(lineAddError.Message ?? "Failed to add item to basket");
        }

        var persistedProductLineItem = basketAfterProductAdd.LineItems
            .Where(li =>
                li.LineItemType == LineItemType.Product &&
                li.ProductId == product.Id &&
                string.Equals(li.Sku, productLineItem.Sku, StringComparison.Ordinal) &&
                string.Equals(
                    li.GetAddonSelectionSignature() ?? string.Empty,
                    addonSelectionSignature ?? string.Empty,
                    StringComparison.Ordinal) &&
                string.Equals(
                    CustomAndProtectedPropertiesExtensions.ComputeCustomPropertiesHash(li.CustomPropertiesJson),
                    expectedCustomHash,
                    StringComparison.Ordinal) &&
                string.Equals(
                    li.GetSellingPlanMergeKey(),
                    expectedSellingPlanKey,
                    StringComparison.Ordinal))
            .OrderByDescending(li => li.DateUpdated)
            .FirstOrDefault();

        if (persistedProductLineItem != null)
        {
            productLineItem = persistedProductLineItem;
        }

        // Handle add-ons if any
        var addonLineItems = new List<LineItem>();

        if (normalizedAddons.Count > 0 && product.ProductRoot?.ProductOptions != null)
        {
            var valueLookup = addonOptions
                .SelectMany(o => o.ProductOptionValues.Select(v => (Option: o, Value: v)))
                .ToDictionary(x => x.Value.Id, x => x);

            foreach (var addon in normalizedAddons)
            {
                if (!valueLookup.TryGetValue(addon.ValueId, out var ov))
                    continue;

                var addonLineItem = lineItemFactory.CreateAddonForBasket(
                    product,
                    ov.Option,
                    ov.Value,
                    productLineItem.Sku ?? string.Empty,
                    productLineItem.Id,
                    parameters.Quantity);

                await AddToBasket(new AddToBasketParameters
                {
                    ItemToAdd = addonLineItem,
                    CustomerId = parameters.CustomerId
                }, cancellationToken);

                addonLineItems.Add(addonLineItem);
            }
        }

        // Get updated basket to return
        var basket = await GetBasket(new GetBasketParameters { CustomerId = parameters.CustomerId }, cancellationToken);

        return basket != null
            ? AddProductWithAddonsResult.Successful(basket, productLineItem, addonLineItems)
            : AddProductWithAddonsResult.Failed("Failed to retrieve basket after adding items");
    }

    /// <summary>
    /// Update line item quantity in basket
    /// </summary>
    public async Task UpdateLineItemQuantity(Guid lineItemId, int quantity, string? countryCode = null, CancellationToken cancellationToken = default)
    {
        var existingBasket = await GetBasket(new GetBasketParameters(), cancellationToken);
        if (existingBasket == null || RefuseChangeToQuote(existingBasket, lineItemId))
        {
            return;
        }

        if (quantity > Constants.Basket.MaxLineItemQuantity)
        {
            existingBasket.Errors.Add(new BasketError
            {
                Message = $"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}",
                RelatedLineItemId = lineItemId
            });
            if (httpContextAccessor.HttpContext != null)
            {
                httpContextAccessor.HttpContext.Items[BasketCacheKey] = existingBasket;
            }
            return;
        }

        var basketId = existingBasket.Id;
        Basket? basket = null;
        LineItem? updatedLineItem = null;
        var oldQuantity = 0;
        var publishQuantityChanged = false;
        var publishRemoved = false;

        const int maxRetries = 3;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            updatedLineItem = null;
            oldQuantity = 0;
            publishQuantityChanged = false;
            publishRemoved = false;

            try
            {
                // Phase 1 (scope): Load fresh basket from DB
                {
                    using var loadScope = efCoreScopeProvider.CreateScope();
                    basket = await loadScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
                    loadScope.Complete();
                }

                if (basket == null)
                {
                    httpContextAccessor.HttpContext?.Items.Remove(BasketCacheKey); // Paid meanwhile
                    return;
                }

                // Phase 2 (no scope): Mutate line item, dependent add-ons/discounts, calculate, refresh discounts
                updatedLineItem = basket.LineItems.FirstOrDefault(li => li.Id == lineItemId);
                if (updatedLineItem == null)
                {
                    return;
                }

                if (updatedLineItem.LineItemType is not (LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard))
                {
                    basket.Errors.Add(new BasketError
                    {
                        Message = "Add-on and system line item quantities cannot be modified directly. Update the parent item quantity instead.",
                        RelatedLineItemId = lineItemId
                    });
                    if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                    return;
                }

                if (quantity <= 0)
                {
                    var removingNotification = new BasketItemRemovingNotification(basket, updatedLineItem);
                    if (await notificationPublisher.PublishCancelableAsync(removingNotification, cancellationToken))
                    {
                        basket.Errors.Add(new BasketError
                        {
                            Message = removingNotification.CancelReason ?? "Item removal was cancelled",
                            RelatedLineItemId = lineItemId
                        });
                        if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                        return;
                    }

                    basket.LineItems.Remove(updatedLineItem);

                    // Remove dependent add-on and linked discount line items so they are never orphaned
                    var dependentItems = basket.LineItems
                        .Where(li => li.IsAddonLinkedToParent(updatedLineItem)
                            || IsDiscountLinkedToBasketItem(li, updatedLineItem))
                        .ToList();

                    foreach (var dep in dependentItems)
                    {
                        basket.LineItems.Remove(dep);
                    }

                    await CalculateBasketAsync(
                        new CalculateBasketParameters
                        {
                            Basket = basket,
                            CountryCode = countryCode
                        },
                        cancellationToken);

                    if (checkoutDiscountService != null)
                    {
                        var refreshRes = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                            basket,
                            countryCode,
                            cancellationToken);
                        StoreLastBasketWarnings(refreshRes.Messages);
                    }

                    publishRemoved = true;
                    basket.DateUpdated = DateTime.UtcNow;
                }
                else
                {
                    oldQuantity = updatedLineItem.Quantity;

                    // Publish cancelable notification before changing quantity
                    var changingNotification = new BasketItemQuantityChangingNotification(basket, updatedLineItem, oldQuantity, quantity);
                    if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
                    {
                        basket.Errors.Add(new BasketError
                        {
                            Message = changingNotification.CancelReason ?? "Item quantity change was cancelled",
                            RelatedLineItemId = lineItemId
                        });
                        if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                        return;
                    }

                    // Note: Stock validation happens at order submission time via IInventoryService.
                    // The basket accepts any quantity; final validation occurs when creating the order.
                    await ((ILineQuantityService)this).SetQuantityAsync(basket, updatedLineItem, quantity, countryCode, cancellationToken);

                    basket.DateUpdated = DateTime.UtcNow;
                    await CalculateBasketAsync(
                        new CalculateBasketParameters
                        {
                            Basket = basket,
                            CountryCode = countryCode
                        },
                        cancellationToken);

                    if (checkoutDiscountService != null)
                    {
                        var refreshRes = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                            basket,
                            countryCode,
                            cancellationToken);
                        StoreLastBasketWarnings(refreshRes.Messages);
                    }

                    publishQuantityChanged = true;
                }

                // Phase 3 (scope): Persist basket with optimistic concurrency
                {
                    using var saveScope = efCoreScopeProvider.CreateScope();
                    await saveScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        db.Baskets.Update(basket);
                        basket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    saveScope.Complete();
                }

                if (httpContextAccessor.HttpContext != null)
                {
                    // N-246: If the shopper just emptied a recovered basket while a set-aside basket exists,
                    // clear the per-request cache so the immediate GetBasket call can return to the set-aside basket.
                    if (basket.LineItems.Count == 0 &&
                        (basket.CustomerId.HasValue || SetAsideBasketCookie.Read(httpContextAccessor.HttpContext, storeContext).Count > 0))
                    {
                        httpContextAccessor.HttpContext.Items.Remove(BasketCacheKey);
                    }
                    else
                    {
                        httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                    }
                }
                break;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(
                        ex,
                        "Basket {BasketId} was modified concurrently during {OperationName} (attempt {Attempt}). Retrying.",
                        basketId,
                        nameof(UpdateLineItemQuantity),
                        attempt + 1);
                    continue;
                }

                logger.LogError(
                    ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in {OperationName}.",
                    basketId,
                    maxRetries,
                    nameof(UpdateLineItemQuantity));
                throw;
            }
        }

        if (basket == null || updatedLineItem == null)
        {
            return;
        }

        await ClearSessionShippingQuotesAsync(basket.Id, cancellationToken);

        if (quantity <= 0)
        {
            if (abandonedCheckoutService != null)
            {
                await abandonedCheckoutService.TrackCheckoutActivityAsync(basket.Id, cancellationToken);
            }

            if (publishRemoved)
            {
                await notificationPublisher.PublishAsync(
                    new BasketItemRemovedNotification(basket, updatedLineItem), cancellationToken);
            }

            return;
        }

        if (publishQuantityChanged)
        {
            // Track checkout activity for abandoned cart recovery (if checkout started)
            if (abandonedCheckoutService != null)
            {
                await abandonedCheckoutService.TrackCheckoutActivityAsync(basket.Id, cancellationToken);
            }

            await notificationPublisher.PublishAsync(
                new BasketItemQuantityChangedNotification(basket, updatedLineItem, oldQuantity, quantity), cancellationToken);
        }
    }

    /// <summary>
    /// Remove line item from basket
    /// </summary>
    public async Task RemoveLineItem(Guid lineItemId, string? countryCode = null, CancellationToken cancellationToken = default)
    {
        var existingBasket = await GetBasket(new GetBasketParameters(), cancellationToken);
        if (existingBasket == null || RefuseChangeToQuote(existingBasket, lineItemId))
        {
            return;
        }

        var basketId = existingBasket.Id;
        Basket? basket = null;
        LineItem? removedItem = null;

        const int maxRetries = 3;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            removedItem = null;

            try
            {
                // Phase 1 (scope): Load fresh basket from DB
                {
                    using var loadScope = efCoreScopeProvider.CreateScope();
                    basket = await loadScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
                    loadScope.Complete();
                }

                if (basket == null)
                {
                    httpContextAccessor.HttpContext?.Items.Remove(BasketCacheKey); // Paid meanwhile
                    return;
                }

                // Phase 2 (no scope): Validate, remove line item + dependents, recalculate
                var itemToRemove = basket.LineItems.FirstOrDefault(item => item.Id == lineItemId);
                if (itemToRemove != null)
                {
                    if (itemToRemove.LineItemType is not (LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon))
                    {
                        basket.Errors.Add(new BasketError
                        {
                            Message = "System line items cannot be removed directly. Remove the parent item instead.",
                            RelatedLineItemId = lineItemId
                        });
                        if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                        return;
                    }

                    LineItem? parentLineForAddonRemoval = null;
                    if (itemToRemove.LineItemType == LineItemType.Addon)
                    {
                        var (isRequiredBlocked, parentLine) = await IsRequiredAddonRemovalBlockedAsync(basket, itemToRemove, cancellationToken);
                        if (isRequiredBlocked)
                        {
                            basket.Errors.Add(new BasketError
                            {
                                Message = "Required add-ons cannot be removed directly. Remove the parent item instead.",
                                RelatedLineItemId = lineItemId
                            });
                            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                            return;
                        }

                        parentLineForAddonRemoval = parentLine;
                    }

                    var removingNotification = new BasketItemRemovingNotification(basket, itemToRemove);
                    if (await notificationPublisher.PublishCancelableAsync(removingNotification, cancellationToken))
                    {
                        basket.Errors.Add(new BasketError
                        {
                            Message = removingNotification.CancelReason ?? "Item removal was cancelled",
                            RelatedLineItemId = lineItemId
                        });
                        if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                        return;
                    }

                    basket.LineItems.Remove(itemToRemove);

                    if (parentLineForAddonRemoval != null)
                    {
                        RebuildParentAddonSelectionSignature(basket, parentLineForAddonRemoval);
                    }

                    var dependentItems = basket.LineItems
                        .Where(li => li.IsAddonLinkedToParent(itemToRemove)
                            || IsDiscountLinkedToBasketItem(li, itemToRemove))
                        .ToList();

                    foreach (var dep in dependentItems)
                    {
                        basket.LineItems.Remove(dep);
                    }

                    await CalculateBasketAsync(
                        new CalculateBasketParameters { Basket = basket, CountryCode = countryCode },
                        cancellationToken);

                    if (checkoutDiscountService != null)
                    {
                        var refreshRes = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                            basket,
                            countryCode,
                            cancellationToken);
                        StoreLastBasketWarnings(refreshRes.Messages);
                    }

                    removedItem = itemToRemove;
                }
                else
                {
                    basket.Errors.Add(new()
                    {
                        Message = "Unable to find line item to remove",
                        RelatedLineItemId = lineItemId
                    });
                }

                basket.DateUpdated = DateTime.UtcNow;

                // Phase 3 (scope): Persist basket with optimistic concurrency
                {
                    using var saveScope = efCoreScopeProvider.CreateScope();
                    await saveScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        db.Baskets.Update(basket);
                        basket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    saveScope.Complete();
                }

                if (httpContextAccessor.HttpContext != null)
                {
                    // N-246: If the shopper just emptied a recovered basket while a set-aside basket exists,
                    // clear the per-request cache so the immediate GetBasket call can return to the set-aside basket.
                    if (basket.LineItems.Count == 0 &&
                        (basket.CustomerId.HasValue || SetAsideBasketCookie.Read(httpContextAccessor.HttpContext, storeContext).Count > 0))
                    {
                        httpContextAccessor.HttpContext.Items.Remove(BasketCacheKey);
                    }
                    else
                    {
                        httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
                    }
                }
                break;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(
                        ex,
                        "Basket {BasketId} was modified concurrently during {OperationName} (attempt {Attempt}). Retrying.",
                        basketId,
                        nameof(RemoveLineItem),
                        attempt + 1);
                    continue;
                }

                logger.LogError(
                    ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in {OperationName}.",
                    basketId,
                    maxRetries,
                    nameof(RemoveLineItem));
                throw;
            }
        }

        // Phase 4 (after commit): Clear stale quotes, track checkout activity & publish notification
        if (basket != null && removedItem != null)
        {
            await ClearSessionShippingQuotesAsync(basket.Id, cancellationToken);

            if (abandonedCheckoutService != null)
            {
                await abandonedCheckoutService.TrackCheckoutActivityAsync(basket.Id, cancellationToken);
            }

            await notificationPublisher.PublishAsync(
                new BasketItemRemovedNotification(basket, removedItem),
                cancellationToken);
        }
    }

    private async Task ClearSessionShippingQuotesAsync(Guid basketId, CancellationToken cancellationToken)
    {
        if (httpContextAccessor.HttpContext == null)
        {
            return;
        }

        try
        {
            var session = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);
            if (session.QuotedShippingCosts.Count > 0)
            {
                await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
                {
                    BasketId = basketId,
                    Selections = session.SelectedShippingOptions,
                    DeliveryDates = session.SelectedDeliveryDates,
                    QuotedCosts = new Dictionary<Guid, QuotedShippingCost>()
                }, cancellationToken);
            }
        }
        catch (InvalidOperationException)
        {
            // Session middleware may not be configured in background/API-only test contexts
        }
    }

    /// <summary>
    /// Delete basket (used after order completion)
    /// </summary>
    public async Task DeleteBasket(Guid basketId, CancellationToken cancellationToken = default)
    {
        Basket? basketToDelete;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            basketToDelete = await readScope.ExecuteWithContextAsync(async db =>
                await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
            readScope.Complete();
        }

        if (basketToDelete == null)
        {
            return;
        }

        var clearingNotification = new BasketClearingNotification(basketToDelete);
        if (await notificationPublisher.PublishCancelableAsync(clearingNotification, cancellationToken))
        {
            return;
        }

        Basket? deletedBasket;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            deletedBasket = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.Baskets.FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken);
                if (tracked == null)
                {
                    return null;
                }

                db.Baskets.Remove(tracked);
                await db.SaveChangesAsync(cancellationToken);
                return tracked;
            });
            writeScope.Complete();
        }

        // Publish notification and clear cookie/per-request cache AFTER scope completion
        if (deletedBasket != null)
        {
            var httpContext = httpContextAccessor.HttpContext;
            if (httpContext != null)
            {
                if (httpContext.Items.TryGetValue(BasketCacheKey, out var cached) &&
                    cached is Basket cachedBasket &&
                    cachedBasket.Id == basketId)
                {
                    httpContext.Items.Remove(BasketCacheKey);
                }

                httpContext.Response.Cookies.Delete(
                    StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext),
                    StorefrontCookieHelper.BuildDeleteOptions(
                        _settings.Cookies,
                        httpContext,
                        httpOnly: true));
            }

            await notificationPublisher.PublishAsync(
                new BasketClearedNotification(deletedBasket), cancellationToken);
        }
    }

    // Convenience facade methods for locations
    public Task<IReadOnlyCollection<CountryAvailability>> GetAvailableCountriesAsync(
        GetAvailableShippingCountriesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        return _locationsService.GetAvailableCountriesAsync(
            new GetAvailableCountriesParameters(),
            cancellationToken);
    }

    public async Task<IReadOnlyCollection<RegionAvailability>> GetAvailableRegionsAsync(
        GetAvailableShippingRegionsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var countryCode = parameters.CountryCode;

        // Start from globally available regions (warehouse service regions + catalog)
        var regions = await _locationsService.GetAvailableRegionsAsync(
            new GetAvailableRegionsParameters { CountryCode = countryCode },
            cancellationToken);

        // If no basket or no product items, return the base regions
        var basket = await GetBasket(new GetBasketParameters(), cancellationToken);
        if (basket == null || !basket.LineItems.Any(li => li.ProductId.HasValue))
        {
            return regions;
        }

        // Load products with shipping info for current basket
        var productIds = basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        List<Product> productList;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            productList = await scope.ExecuteWithContextAsync(async db =>
            {
                // Reuse the same includes used by ShippingQuoteService to ensure consistency
                return await db.Products
                    .Include(product => product.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses)
                            .ThenInclude(prw => prw.Warehouse)
                                .ThenInclude(w => w!.ShippingOptions)
                                    
                    .Include(product => product.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses)
                            .ThenInclude(prw => prw.Warehouse)
                                
                    .Include(product => product.ShippingOptions)
                        
                    .Include(product => product.ShippingOptions)
                        .ThenInclude(option => option.Warehouse)
                            
                    .AsSplitQuery()
                    .AsNoTracking()
                    .Where(product => productIds.Contains(product.Id))
                    .ToListAsync(cancellationToken);
            });
            scope.Complete();
        }

        var products = productList.ToDictionary(p => p.Id);

        // Enforce multi-store warehouse allowlist on product warehouses/shipping options
        IReadOnlySet<Guid>? allowedWarehouseIds = multiStoreService != null && storeContext != null
            ? await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken)
            : null;
        if (allowedWarehouseIds != null)
        {
            foreach (var product in productList)
            {
                if (product.ProductRoot?.ProductRootWarehouses != null)
                {
                    product.ProductRoot.ProductRootWarehouses = product.ProductRoot.ProductRootWarehouses
                        .Where(prw => allowedWarehouseIds.Contains(prw.WarehouseId))
                        .ToList();
                }

                if (product.ShippingOptions != null)
                {
                    product.ShippingOptions = product.ShippingOptions
                        .Where(so => so.WarehouseId == Guid.Empty || allowedWarehouseIds.Contains(so.WarehouseId))
                        .ToList();
                }
            }
        }

        // If any basket product is missing, fall back to base regions
        if (products.Count == 0)
        {
            return regions;
        }

        // Filter regions so that all basket items have at least one valid shipping option to that region
        // Uses ProductExtensions.GetValidShippingOptionsForCountry to match provider logic
        var filtered = regions
            .Where(r =>
            {
                foreach (var li in basket.LineItems.Where(x => x.ProductId.HasValue))
                {
                    if (!products.TryGetValue(li.ProductId!.Value, out var product))
                    {
                        return false;
                    }

                    // Digital products do not require physical shipping
                    if (product.ProductRoot?.IsDigitalProduct == true)
                    {
                        continue;
                    }

                    var hasValid = Merchello.Core.Products.Extensions.ProductExtensions
                        .GetShippingAmountForCountry(product, countryCode, r.RegionCode, shippingCostResolver)
                        .HasValue;

                    if (!hasValid)
                    {
                        return false;
                    }
                }
                return true;
            })
            .ToList();

        // If filtering drops every region (e.g. an unshippable item or dynamic-only carrier is in the basket),
        // fall back to the warehouse-serviceable regions so the State/Province dropdown still renders cleanly
        // while item-level shipping errors are surfaced in the Shipping section.
        return filtered.Count > 0 ? filtered : regions;
    }

    /// <summary>
    /// Gets all countries from the locality catalog (for billing address which has no restrictions).
    /// </summary>
    public Task<IReadOnlyCollection<CountryInfo>> GetAllCountriesAsync(
        GetAvailableBillingCountriesParameters parameters,
        CancellationToken cancellationToken = default)
        => localityCatalog.GetCountriesAsync(cancellationToken);

    /// <summary>
    /// Gets all regions for a country from the locality catalog (for billing address which has no restrictions).
    /// </summary>
    public Task<IReadOnlyCollection<SubdivisionInfo>> GetAllRegionsAsync(
        GetAvailableBillingRegionsParameters parameters,
        CancellationToken cancellationToken = default)
        => localityCatalog.GetRegionsAsync(parameters.CountryCode, cancellationToken);

    /// <summary>
    /// Creates a new basket with the specified currency
    /// </summary>
    public Basket CreateBasket(string? currency = null, string? currencySymbol = null, Guid? customerId = null)
    {
        if (!string.IsNullOrWhiteSpace(currency) && !string.IsNullOrWhiteSpace(currencySymbol))
        {
            var explicitBasket = basketFactory.Create(customerId, currency, currencySymbol);
            orderAttributionService?.ApplyToBasket(explicitBasket);
            return explicitBasket;
        }

        var effectiveSettings = _storeSettingsService?.GetCachedOrReadRuntimeSettings().Merchello ?? _settings;
        var resolvedCurrency = !string.IsNullOrWhiteSpace(currency)
            ? currency
            : effectiveSettings.StoreCurrencyCode;
        var resolvedSymbol = !string.IsNullOrWhiteSpace(currencySymbol)
            ? currencySymbol
            : (string.Equals(resolvedCurrency, effectiveSettings.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(effectiveSettings.CurrencySymbol)
                ? effectiveSettings.CurrencySymbol
                : currencyService.GetCurrency(resolvedCurrency).Symbol);

        var createdBasket = basketFactory.Create(
            customerId,
            resolvedCurrency,
            resolvedSymbol);
        orderAttributionService?.ApplyToBasket(createdBasket);
        return createdBasket;
    }

    public async Task<Basket> CreateBasketAsync(
        string? currency = null,
        string? currencySymbol = null,
        Guid? customerId = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(currency) && !string.IsNullOrWhiteSpace(currencySymbol))
        {
            var explicitBasket = basketFactory.Create(customerId, currency, currencySymbol);
            orderAttributionService?.ApplyToBasket(explicitBasket);
            return explicitBasket;
        }

        var effectiveSettings = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello
            : _settings;
        var resolvedCurrency = !string.IsNullOrWhiteSpace(currency)
            ? currency
            : effectiveSettings.StoreCurrencyCode;
        var resolvedSymbol = !string.IsNullOrWhiteSpace(currencySymbol)
            ? currencySymbol
            : (string.Equals(resolvedCurrency, effectiveSettings.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(effectiveSettings.CurrencySymbol)
                ? effectiveSettings.CurrencySymbol
                : currencyService.GetCurrency(resolvedCurrency).Symbol);

        var createdBasket = basketFactory.Create(
            customerId,
            resolvedCurrency,
            resolvedSymbol);
        orderAttributionService?.ApplyToBasket(createdBasket);
        return createdBasket;
    }

    private async Task<(string CurrencyCode, string CurrencySymbol)> ResolveInitialBasketCurrencyAsync(
        MerchelloSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        var storeCurrency = effectiveSettings.StoreCurrencyCode;
        var storeSymbol = !string.IsNullOrWhiteSpace(effectiveSettings.CurrencySymbol)
            ? effectiveSettings.CurrencySymbol
            : currencyService.GetCurrency(storeCurrency).Symbol;

        var httpContext = httpContextAccessor.HttpContext;
        var currencyCookieName = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.Currency, storeContext);
        if (httpContext?.Request.Cookies.TryGetValue(currencyCookieName, out var cookieCurrency) == true &&
            !string.IsNullOrWhiteSpace(cookieCurrency))
        {
            var normalized = cookieCurrency.Trim().ToUpperInvariant();
            if (normalized.Length == 3 && normalized.All(char.IsAsciiLetter))
            {
                if (string.Equals(normalized, storeCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    return (storeCurrency, storeSymbol);
                }

                var rate = await exchangeRateCache.GetRateAsync(storeCurrency, normalized, cancellationToken);
                if (rate is > 0m)
                {
                    return (normalized, currencyService.GetCurrency(normalized).Symbol);
                }
            }
        }

        return (storeCurrency, storeSymbol);
    }

    /// <summary>
    /// Updates the customer's display currency preference without converting basket amounts.
    /// Basket amounts always remain in store currency; display conversion happens at render time.
    /// </summary>
    public async Task<CrudResult<Basket>> ConvertBasketCurrencyAsync(
        ConvertBasketCurrencyParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();
        var newCurrencyCode = parameters.NewCurrencyCode;

        // Store currency is the source of truth - validate exchange rate availability even when basket is empty
        // so unsupported/fictional currency codes cannot poison storefront currency cookies.
        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var storeCurrencyCode = effectiveSettings.StoreCurrencyCode;
        var isStoreCurrency = string.Equals(storeCurrencyCode, newCurrencyCode, StringComparison.OrdinalIgnoreCase);

        decimal? rate = isStoreCurrency
            ? 1m
            : await exchangeRateCache.GetRateAsync(storeCurrencyCode, newCurrencyCode, cancellationToken);

        if (rate is null or <= 0m)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Exchange rate unavailable: {storeCurrencyCode} → {newCurrencyCode}. Unable to change display currency.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Get the current basket
        var basket = await GetBasket(new GetBasketParameters(), cancellationToken);

        // The agent decides about the currency of its checkout. The visitor's choice is for the shop's own pages.
        if (AgentBasket.IsAgentBasket(basket))
        {
            return result;
        }

        // If basket is empty or null, currency is validated and nothing to mutate on basket
        if (basket == null || basket.LineItems.Count == 0)
        {
            result.ResultObject = basket;
            return result;
        }

        // If basket is already in the requested currency, nothing to change
        if ((await GetEffectiveSettingsAsync(cancellationToken)).IsSameCurrency(basket.Currency, newCurrencyCode))
        {
            result.ResultObject = basket;
            return result;
        }

        var basketId = basket.Id;
        var currencySymbol = string.Equals(storeCurrencyCode, newCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(effectiveSettings.CurrencySymbol)
            ? effectiveSettings.CurrencySymbol
            : currencyService.GetCurrency(newCurrencyCode).Symbol;
        const int maxRetries = 3;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            Basket? updatedBasket = null;

            try
            {
                result.Messages.Clear();

                Basket? candidateBasket;
                using (var readScope = efCoreScopeProvider.CreateScope())
                {
                    candidateBasket = await readScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
                    readScope.Complete();
                }

                if (candidateBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                if (QuotedBasket.IsQuote(candidateBasket))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Currency cannot be changed on a quoted draft order.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // Publish "Before" notification outside DB scope - handlers can cancel
                var changingNotification = new BasketCurrencyChangingNotification(
                    candidateBasket, storeCurrencyCode, newCurrencyCode, rate.Value);

                if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = changingNotification.CancelReason ?? "Currency change cancelled.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                updatedBasket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                if (updatedBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // NOTE: We intentionally do NOT convert basket amounts here.
                // Basket amounts always stay in store currency.
                // Display conversion happens at render time using DisplayCurrencyExtensions.
                updatedBasket.Currency = newCurrencyCode;
                updatedBasket.CurrencySymbol = currencySymbol;

                // Refresh Market / Fixed Price List overrides for the new presentment currency outside DB scope.
                // They are saved together with the currency: see InitializeCheckoutAsync.
                var pricesChanged = await RefreshBasketLineItemPricesAsync(updatedBasket, cancellationToken, repriceFrozenLines: true);
                if (pricesChanged)
                {
                    await CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = updatedBasket,
                        CountryCode = updatedBasket.ShippingAddress?.CountryCode
                    }, cancellationToken);

                    if (checkoutDiscountService != null)
                    {
                        await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                            updatedBasket,
                            updatedBasket.ShippingAddress?.CountryCode,
                            cancellationToken);
                    }
                }

                updatedBasket.DateUpdated = DateTime.UtcNow;
                await UpdateLoadedBasketAsync(updatedBasket, cancellationToken);

                if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;

                // Publish "After" notification AFTER scope disposal
                await notificationPublisher.PublishAsync(
                    new BasketCurrencyChangedNotification(updatedBasket, storeCurrencyCode, newCurrencyCode, rate.Value),
                    cancellationToken);

                result.ResultObject = updatedBasket;
                return result;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} was modified concurrently during ConvertBasketCurrencyAsync (attempt {Attempt}). Retrying.",
                        basketId, attempt + 1);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in ConvertBasketCurrencyAsync.",
                    basketId, maxRetries);
                throw;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<Basket> EnsureBasketCurrencyAsync(
        EnsureBasketCurrencyParameters parameters,
        CancellationToken cancellationToken = default)
    {
        if (QuotedBasket.IsQuote(parameters.Basket) ||
            (!string.IsNullOrEmpty(parameters.Basket.Currency) &&
             AgentBasket.IsAgentBasket(parameters.Basket) &&
             !ProtocolExecutionContext.IsProtocolExecution))
        {
            return parameters.Basket;
        }

        if (string.IsNullOrEmpty(parameters.Basket.Currency) ||
            !string.Equals(parameters.Basket.Currency, parameters.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            var basketId = parameters.Basket.Id;
            var currencySettings = await GetEffectiveSettingsAsync(cancellationToken);
            const int maxRetries = 3;

            for (var attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    var storedBasket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                    var updatedBasket = storedBasket ?? parameters.Basket;
                    var isNewCurrency = storedBasket == null ||
                                        !string.Equals(updatedBasket.Currency, parameters.CurrencyCode, StringComparison.OrdinalIgnoreCase);
                    var isOtherCurrency = !currencySettings.IsSameCurrency(updatedBasket.Currency, parameters.CurrencyCode);
                    if (isNewCurrency)
                    {
                        updatedBasket.Currency = parameters.CurrencyCode;
                        updatedBasket.CurrencySymbol = parameters.CurrencySymbol;
                        updatedBasket.DateUpdated = DateTime.UtcNow;
                    }

                    if (storedBasket == null && IsStored(updatedBasket))
                    {
                        // Paid meanwhile. The caller's own check for a paid order gives the shopper the answer.
                        httpContextAccessor.HttpContext?.Items.Remove(BasketCacheKey);
                        return updatedBasket;
                    }

                    // Refresh Market / Fixed Price List overrides and currency-scoped discounts for the newly active currency.
                    // They are saved together with the currency: see InitializeCheckoutAsync.
                    var shouldRecalc = await RefreshBasketLineItemPricesAsync(updatedBasket, cancellationToken, repriceFrozenLines: isOtherCurrency);
                    if (checkoutDiscountService != null && !QuotedBasket.IsQuote(updatedBasket))
                    {
                        var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                            updatedBasket,
                            updatedBasket.ShippingAddress?.CountryCode,
                            cancellationToken);
                        updatedBasket = refreshResult.ResultObject ?? updatedBasket;
                        shouldRecalc = true;
                    }

                    if (shouldRecalc)
                    {
                        await CalculateBasketAsync(new CalculateBasketParameters
                        {
                            Basket = updatedBasket,
                            CountryCode = updatedBasket.ShippingAddress?.CountryCode
                        }, cancellationToken);
                    }

                    if (shouldRecalc || isNewCurrency)
                    {
                        await SaveBasketAsync(new SaveBasketParameters { Basket = updatedBasket }, cancellationToken);
                    }

                    if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;
                    return updatedBasket;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    if (attempt < maxRetries - 1)
                    {
                        logger.LogWarning(ex,
                            "Basket {BasketId} was modified concurrently during EnsureBasketCurrencyAsync (attempt {Attempt}). Retrying.",
                            basketId, attempt + 1);
                        continue;
                    }

                    logger.LogError(ex,
                        "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in EnsureBasketCurrencyAsync.",
                        basketId, maxRetries);
                    throw;
                }
                catch (DbUpdateException ex) when (attempt < maxRetries - 1 && !IsTransientSqliteLockException(ex))
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} concurrent insert race during EnsureBasketCurrencyAsync (attempt {Attempt}). Retrying.",
                        basketId, attempt + 1);
                    continue;
                }
            }
        }

        return parameters.Basket;
    }

    /// <summary>
    /// Creates a line item for a product with metadata for discount matching and display
    /// </summary>
    public LineItem CreateLineItem(Products.Models.Product product, int quantity = 1)
    {
        var lineItem = lineItemFactory.CreateFromProduct(product, quantity);

        // Add product metadata for discount matching (used by discount engine for targeting)
        lineItem.ExtendedData[Constants.ExtendedDataKeys.ProductRootId] = product.ProductRootId.ToString();

        // ProductRoot must be loaded for ProductTypeId, Categories, and display data
        var productRoot = product.ProductRoot;
        if (productRoot != null)
        {
            var isDigital = productRoot.IsDigitalProduct;
            lineItem.ExtendedData["IsDigital"] = isDigital;
            lineItem.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct] = !isDigital;

            lineItem.ExtendedData[Constants.ExtendedDataKeys.ProductTypeId] = productRoot.ProductTypeId.ToString();

            // Add collection IDs (including empty list marker when loaded so discount context knows collections were resolved)
            var collectionIds = productRoot.Collections.Select(c => c.Id).ToList();
            lineItem.ExtendedData[Constants.ExtendedDataKeys.CollectionIds] = JsonSerializer.Serialize(collectionIds);

            if (product.Filters is { Count: > 0 })
            {
                var filterIds = product.Filters.Select(f => f.Id).ToList();
                lineItem.ExtendedData[Constants.ExtendedDataKeys.FilterIds] = JsonSerializer.Serialize(filterIds);
            }

            if (productRoot.IsSubscriptionProduct)
            {
                lineItem.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
                if (productRoot.SubscriptionBillingInterval.HasValue)
                {
                    lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] =
                        productRoot.SubscriptionBillingInterval.Value.ToString();
                }

                lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount] =
                    productRoot.SubscriptionBillingIntervalCount ?? 1;
                lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionTrialDays] =
                    productRoot.SubscriptionTrialDays ?? 0;
            }

            // Store root name for display (e.g., "Premium V-Neck" instead of variant name "S-Grey")
            lineItem.ExtendedData[Constants.ExtendedDataKeys.ProductRootName] = productRoot.RootName ?? "";

            // Store variant name as fallback when options can't be extracted
            if (!string.IsNullOrWhiteSpace(product.Name) && product.Name != productRoot.RootName)
            {
                lineItem.ExtendedData[Constants.ExtendedDataKeys.VariantName] = product.Name;
            }

            // Extract and store selected option name/value pairs for display
            if (!string.IsNullOrWhiteSpace(product.VariantOptionsKey))
            {
                var optionCount = productRoot.ProductOptions?.Count ?? 0;
                logger.LogDebug(
                    "CreateLineItem: Product {ProductId} has VariantOptionsKey={Key}, ProductOptions.Count={OptionCount}",
                    product.Id, product.VariantOptionsKey, optionCount);

                if (optionCount > 0)
                {
                    var selectedOptions = ExtractSelectedOptions(product.VariantOptionsKey, productRoot.ProductOptions!);
                    logger.LogDebug("CreateLineItem: ExtractSelectedOptions returned {Count} options", selectedOptions.Count);

                    if (selectedOptions.Count > 0)
                    {
                        lineItem.ExtendedData[Constants.ExtendedDataKeys.SelectedOptions] =
                            JsonSerializer.Serialize(selectedOptions);
                    }
                }
            }
        }

        return lineItem;
    }

    /// <summary>
    /// Extracts selected option name/value pairs from a variant options key.
    /// </summary>
    private static List<Accounting.Models.SelectedOption> ExtractSelectedOptions(
        string variantOptionsKey,
        List<Products.Models.ProductOption> productOptions)
    {
        // Parse VariantOptionsKey - comma-separated GUIDs (simple split)
        var keyParts = variantOptionsKey.Split(',')
            .Select(k => Guid.TryParse(k.Trim(), out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue)
            .Select(g => g!.Value)
            .ToHashSet();

        var selected = new List<Accounting.Models.SelectedOption>();
        foreach (var option in productOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder))
        {
            var matchingValue = option.ProductOptionValues
                .FirstOrDefault(v => keyParts.Contains(v.Id));

            if (matchingValue != null)
            {
                selected.Add(new Accounting.Models.SelectedOption
                {
                    OptionName = option.Name ?? "",
                    ValueName = matchingValue.Name ?? ""
                });
            }
        }

        return selected;
    }

    // Order Grouping Methods

    /// <inheritdoc />
    public async Task<OrderGroupingResult> GetOrderGroupsAsync(
        GetOrderGroupsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var session = parameters.Session;
        var isPickupMode = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ||
            session.SelectedShippingOptions.Values.Any(SelectionKeyExtensions.IsLocalPickup);

        if (!isPickupMode && string.IsNullOrWhiteSpace(session.ShippingAddress.CountryCode))
        {
            return OrderGroupingResult.Fail("Shipping address must have a valid country code");
        }

        // Get all product IDs from basket line items
        var productIds = basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        // Load products with their shipping options (AsNoTracking)
        var products = await productService.GetVariantsByIds(productIds, cancellationToken);
        var productDict = products.ToDictionary(p => p.Id);

        // Fetch this basket's own releasable unpaid invoice reservations so warehouse selection does not
        // show false out-of-stock on the last remaining unit when editing shipping or retrying checkout.
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableReservations =
            basket.Id != Guid.Empty && products.Count > 0
                ? await invoiceService.GetReleasableUnpaidInvoiceReservationsAsync(basket.Id, cancellationToken)
                : null;

        // Resolve the active grouping strategy before loading warehouses so custom strategies
        // (such as vendor grouping) receive full warehouse context matching ShippingService.
        var strategy = orderGroupingStrategyResolver.GetStrategy();
        var useAllWarehouses = !string.Equals(
            strategy.Metadata.Key,
            "default-warehouse",
            StringComparison.OrdinalIgnoreCase);

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(
            multiStoreService,
            cancellationToken);

        Dictionary<Guid, Warehouse> warehouseDict;
        if (useAllWarehouses)
        {
            var warehouses = await warehouseService.GetWarehouses(cancellationToken) ?? [];
            warehouseDict = warehouses.ToDictionary(w => w.Id);
        }
        else
        {
            // Build warehouse lookup from loaded products to avoid loading all warehouses
            warehouseDict = new Dictionary<Guid, Warehouse>();
            foreach (var product in products)
            {
                if (product.ProductRoot?.ProductRootWarehouses != null)
                {
                    foreach (var prw in product.ProductRoot.ProductRootWarehouses)
                    {
                        if (prw.Warehouse == null) continue;
                        warehouseDict.TryAdd(prw.Warehouse.Id, prw.Warehouse);
                    }
                }

                if (product.ProductWarehouses != null)
                {
                    foreach (var pw in product.ProductWarehouses)
                    {
                        if (pw.Warehouse == null) continue;
                        warehouseDict.TryAdd(pw.Warehouse.Id, pw.Warehouse);
                    }
                }
            }

            // Merge store-allowed Click & Collect pickup warehouses so checkout can always surface pickup locations
            var storeWarehouses = await warehouseService.GetWarehouses(cancellationToken) ?? [];
            if (warehouseDict.Count == 0)
            {
                warehouseDict = storeWarehouses.ToDictionary(w => w.Id);
            }
            else
            {
                foreach (var wh in storeWarehouses.Where(w => w.AllowLocalPickup))
                {
                    warehouseDict.TryAdd(wh.Id, wh);
                }
            }
        }

        // Build the context for the grouping strategy
        var extendedData = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(session.FulfillmentMode))
        {
            extendedData[Constants.Shipping.FulfillmentModeContextKey] = session.FulfillmentMode;
        }
        if (session.SelectedPickupWarehouseId.HasValue)
        {
            extendedData[Constants.Shipping.SelectedPickupWarehouseIdContextKey] = session.SelectedPickupWarehouseId.Value;
        }
        if (allowedWarehouseIds != null)
        {
            extendedData[Constants.Shipping.AllowedWarehouseIdsContextKey] = allowedWarehouseIds;
        }

        var context = new OrderGroupingContext
        {
            Basket = basket,
            BillingAddress = session.BillingAddress,
            ShippingAddress = session.ShippingAddress,
            CustomerId = basket.CustomerId,
            CustomerEmail = session.BillingAddress.Email,
            Products = productDict,
            Warehouses = warehouseDict,
            SelectedShippingOptions = session.SelectedShippingOptions,
            ReleasableReservations = releasableReservations,
            ExtendedData = extendedData
        };

        // Execute grouping with the resolved strategy
        var result = await strategy.GroupItemsAsync(context, cancellationToken);

        // Publish modifying notification (handlers can modify result or cancel)
        var strategyKey = strategy.Metadata.Key;
        var modifyingNotification = new OrderGroupingModifyingNotification(context, result, strategyKey);
        if (await notificationPublisher.PublishCancelableAsync(modifyingNotification, cancellationToken))
        {
            return OrderGroupingResult.Fail(modifyingNotification.CancelReason ?? "Order grouping was cancelled");
        }

        // Publish completed notification (read-only observation)
        await notificationPublisher.PublishAsync(
            new OrderGroupingNotification(context, result, strategyKey),
            cancellationToken);

        if (QuotedBasket.IsQuote(basket))
        {
            await PrepareQuoteAsync(basket, cancellationToken);
            if (QuotedBasket.GetTerms(basket) is { } quote)
            {
                QuoteDelivery.Apply(quote, result, currencyService);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> SaveAddressesAsync(
        SaveAddressesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var result = new CrudResult<Basket>();

        if (parameters.IsPartial)
        {
            var basketId = basket.Id;
            Basket? updatedBasket = null;
            var hasChanges = false;
            var existingPartialSession = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);
            var isPickupPartialSession =
                string.Equals(existingPartialSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) &&
                existingPartialSession.SelectedPickupWarehouseId.HasValue;
            const int maxRetries = 3;

            for (var attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    hasChanges = false;
                    string? previousShippingCountry = null;
                    var detailsEmail = string.Empty;

                    // Load the basket and update its address fields. They are saved below, together with the prices of the
                    // country: see InitializeCheckoutAsync.
                    updatedBasket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                    if (updatedBasket != null)
                    {
                        QuoteBuyer.UseIn(updatedBasket, existingPartialSession);
                        previousShippingCountry = updatedBasket.ShippingAddress.CountryCode;
                        hasChanges = BasketPickup.UseChoiceOf(existingPartialSession, updatedBasket);
                        var detailsBefore = DetailsOwner.Read(updatedBasket, isPickupPartialSession);

                        if (!string.IsNullOrWhiteSpace(parameters.Email) && !AgentBasket.KeepsEmail(updatedBasket, parameters.IsEmailOfMember))
                        {
                            updatedBasket.BillingAddress.Email = parameters.Email.Trim();
                            hasChanges = true;
                        }

                        if (parameters.BillingAddress != null)
                        {
                            hasChanges |= UpdateAddressFromDto(updatedBasket.BillingAddress, parameters.BillingAddress);
                        }

                        if (isPickupPartialSession)
                        {
                            // Preserve pickup warehouse shipping address; only sync shopper contact info.
                            if (!string.IsNullOrWhiteSpace(updatedBasket.BillingAddress.Name))
                            {
                                updatedBasket.ShippingAddress.Name = updatedBasket.BillingAddress.Name;
                            }
                            if (!string.IsNullOrWhiteSpace(updatedBasket.BillingAddress.Email))
                            {
                                updatedBasket.ShippingAddress.Email = updatedBasket.BillingAddress.Email;
                            }
                            if (!string.IsNullOrWhiteSpace(updatedBasket.BillingAddress.Phone))
                            {
                                updatedBasket.ShippingAddress.Phone = updatedBasket.BillingAddress.Phone;
                            }
                        }
                        else if (parameters.ShippingSameAsBilling && parameters.BillingAddress != null)
                        {
                            CopyAddress(updatedBasket.BillingAddress, updatedBasket.ShippingAddress);
                            hasChanges = true;
                        }
                        else if (!parameters.ShippingSameAsBilling && parameters.ShippingAddress != null)
                        {
                            hasChanges |= UpdateAddressFromDto(updatedBasket.ShippingAddress, parameters.ShippingAddress);
                        }

                        detailsEmail = DetailsOwner.FindEmail(existingPartialSession, detailsBefore, DetailsOwner.Read(updatedBasket, isPickupPartialSession));
                    }

                    // Sync currency and Market / Fixed Price Lists outside scope
                    if (updatedBasket != null)
                    {
                        var previousCurrency = updatedBasket.Currency;
                        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
                        var shippingCountryChanged = !effectiveSettings.IsSameCountry(previousShippingCountry, updatedBasket.ShippingAddress.CountryCode);

                        if (!parameters.PreserveCurrency && !QuotedBasket.IsQuote(updatedBasket))
                        {
                            await basketCalculationService.SyncBasketCurrencyToCountryAsync(updatedBasket, updatedBasket.ShippingAddress.CountryCode, cancellationToken);
                        }

                        var currencyChanged = !effectiveSettings.IsSameCurrency(previousCurrency, updatedBasket.Currency);
                        var pricesChanged = false;
                        if ((shippingCountryChanged || currencyChanged) && !QuotedBasket.IsQuote(updatedBasket))
                        {
                            if (shippingCountryChanged)
                            {
                                BasketPricingContextHelper.ClearMarket(updatedBasket, effectiveSettings.PricesIncludeTax);
                            }

                            pricesChanged = await RefreshBasketLineItemPricesAsync(
                                updatedBasket,
                                cancellationToken,
                                forceCountryResolution: shippingCountryChanged,
                                repriceFrozenLines: true);
                            if (pricesChanged || shippingCountryChanged || currencyChanged)
                            {
                                await CalculateBasketAsync(new CalculateBasketParameters
                                {
                                    Basket = updatedBasket,
                                    CountryCode = updatedBasket.ShippingAddress.CountryCode,
                                    RegionCode = updatedBasket.ShippingAddress.CountyState?.RegionCode
                                }, cancellationToken);

                                if (checkoutDiscountService != null)
                                {
                                    var discRefresh = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                                        updatedBasket,
                                        updatedBasket.ShippingAddress.CountryCode,
                                        cancellationToken);
                                    updatedBasket = discRefresh.ResultObject ?? updatedBasket;
                                }
                            }
                        }

                        if (hasChanges || currencyChanged || pricesChanged || shippingCountryChanged)
                        {
                            updatedBasket.DateUpdated = DateTime.UtcNow;
                            await UpdateLoadedBasketAsync(updatedBasket, cancellationToken);
                        }
                    }

                    if (updatedBasket == null)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Basket not found",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    if (!hasChanges)
                    {
                        result.ResultObject = updatedBasket;
                        return result;
                    }

                    if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;

                    // The session follows the saved basket, also when the request is aborted now
                    var isMarketingBoxShown = await IsMarketingBoxShownAsync(cancellationToken);
                    var keepsEmailOfAgent = AgentBasket.KeepsEmail(updatedBasket, parameters.IsEmailOfMember);
                    await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
                    {
                        BasketId = updatedBasket.Id,
                        Billing = keepsEmailOfAgent ? WithEmail(updatedBasket.BillingAddress, parameters.Email) : updatedBasket.BillingAddress,
                        Shipping = keepsEmailOfAgent ? WithEmail(updatedBasket.ShippingAddress, parameters.Email) : updatedBasket.ShippingAddress,
                        SameAsBilling = !isPickupPartialSession && parameters.ShippingSameAsBilling,
                        AcceptsMarketing = parameters.AcceptsMarketing,
                        PreserveExistingMarketingPreference = !isMarketingBoxShown,
                        HasExplicitMarketingPreference = isMarketingBoxShown ? parameters.HasExplicitMarketingPreference : false,
                        PreservePickupShippingAddress = isPickupPartialSession,
                        DetailsEmail = detailsEmail
                    }, CancellationToken.None);

                    if (abandonedCheckoutService != null && !keepsEmailOfAgent && !string.IsNullOrWhiteSpace(updatedBasket.BillingAddress.Email))
                    {
                        await abandonedCheckoutService.TrackCheckoutActivityAsync(
                            updatedBasket,
                            updatedBasket.BillingAddress.Email,
                            GetMarketingChoice(parameters, isMarketingBoxShown),
                            cancellationToken);
                    }

                    // The page repeats the choice with every address
                    if (GetMarketingChoice(parameters, isMarketingBoxShown) is { } choice &&
                        (existingPartialSession.HasExplicitMarketingPreference != true || existingPartialSession.AcceptsMarketing != choice))
                    {
                        await SaveMarketingChoiceOfOrderAsync(updatedBasket, choice, cancellationToken);
                    }

                    result.ResultObject = updatedBasket;
                    return result;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    if (attempt < maxRetries - 1)
                    {
                        logger.LogWarning(ex,
                            "Basket {BasketId} was modified concurrently during SaveAddressesAsync (partial) (attempt {Attempt}). Retrying.",
                            basketId, attempt + 1);
                        continue;
                    }

                    logger.LogError(ex,
                        "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in SaveAddressesAsync (partial).",
                        basketId, maxRetries);
                    throw;
                }
                catch (DbUpdateException ex) when (IsTransientSqliteLockException(ex))
                {
                    if (attempt < maxRetries - 1)
                    {
                        var delay = GetSqliteLockRetryDelay(attempt);
                        logger.LogWarning(ex,
                            "Basket {BasketId} hit SQLite lock during SaveAddressesAsync (partial) (attempt {Attempt}). Retrying in {DelayMs}ms.",
                            basketId, attempt + 1, delay.TotalMilliseconds);
                        await Task.Delay(delay, cancellationToken);
                        continue;
                    }

                    logger.LogError(ex,
                        "Basket {BasketId} SQLite lock persisted after {MaxRetries} attempts in SaveAddressesAsync (partial).",
                        basketId, maxRetries);
                    throw;
                }
            }

            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Email) || parameters.BillingAddress == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Email and billing address are required.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        if (!System.Net.Mail.MailAddress.TryCreate(parameters.Email, out _))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Invalid email address format.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Map DTOs to Address models
        var fullBasketId = basket.Id;
        Basket? fullUpdatedBasket = null;
        Address? appliedBillingAddress = null;
        Address? appliedShippingAddress = null;
        var addressesChanged = false;
        var shippingCountryChangedFull = false;
        var fullDetailsEmail = string.Empty;
        var addressSettings = await GetEffectiveSettingsAsync(cancellationToken);
        const int fullMaxRetries = 3;

        for (var attempt = 0; attempt < fullMaxRetries; attempt++)
        {
            try
            {
                // ── Phase 1a (read scope): Load basket snapshot so "Before" notification runs OUTSIDE any DB scope ──
                Basket? candidateFullBasket;
                using (var readScope = efCoreScopeProvider.CreateScope())
                {
                    candidateFullBasket = await readScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == fullBasketId, cancellationToken));
                    readScope.Complete();
                }

                if (candidateFullBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                var existingFullSession = await checkoutSessionService.GetSessionAsync(fullBasketId, cancellationToken);
                var isPickupFullSession =
                    string.Equals(existingFullSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) &&
                    existingFullSession.SelectedPickupWarehouseId.HasValue;

                var billingAddress = MapDtoToAddress(parameters.BillingAddress);
                billingAddress.Email = parameters.Email;

                Address shippingAddress;
                if (isPickupFullSession)
                {
                    var pickupBase = !string.IsNullOrWhiteSpace(existingFullSession.ShippingAddress.CountryCode)
                        ? existingFullSession.ShippingAddress
                        : candidateFullBasket.ShippingAddress;
                    shippingAddress = BuildPickupShippingAddress(pickupBase, billingAddress);
                }
                else
                {
                    shippingAddress = parameters.ShippingSameAsBilling
                        ? billingAddress.Clone()
                        : MapDtoToAddress(parameters.ShippingAddress ?? parameters.BillingAddress);

                    if (!parameters.ShippingSameAsBilling && parameters.ShippingAddress != null)
                    {
                        shippingAddress.Email = parameters.Email;
                    }
                }

                // Publish "Before" notification OUTSIDE DB scope so handlers never nest EFCoreScopes
                var effectiveSameAsBillingFull = !isPickupFullSession && parameters.ShippingSameAsBilling;
                var changingNotification = new CheckoutAddressesChangingNotification(
                    candidateFullBasket, billingAddress, shippingAddress, effectiveSameAsBillingFull);

                if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = changingNotification.CancelReason ?? "Address change cancelled",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // Use potentially modified addresses from handlers
                billingAddress = changingNotification.BillingAddress;
                shippingAddress = changingNotification.ShippingAddress;
                appliedBillingAddress = billingAddress;
                appliedShippingAddress = shippingAddress;

                // Enforce warehouse service regions server-side for physical non-pickup shipments
                if (!isPickupFullSession &&
                    !string.IsNullOrWhiteSpace(shippingAddress.CountryCode) &&
                    await BasketRequiresPhysicalShippingAsync(candidateFullBasket, cancellationToken))
                {
                    var availableCountries = await _locationsService.GetAvailableCountriesAsync(
                        new GetAvailableCountriesParameters(),
                        cancellationToken);
                    if (availableCountries.Count > 0)
                    {
                        var destCountry = shippingAddress.CountryCode.Trim();
                        if (!availableCountries.Any(c => c.Code.Equals(destCountry, StringComparison.OrdinalIgnoreCase)))
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = "We do not ship to the selected country. Please choose a different shipping address.",
                                ResultMessageType = ResultMessageType.Error
                            });
                            return result;
                        }

                        var destRegion = shippingAddress.CountyState?.RegionCode?.Trim();
                        if (!string.IsNullOrWhiteSpace(destRegion))
                        {
                            var catalogRegions = await localityCatalog.GetRegionsAsync(destCountry, cancellationToken);
                            if (catalogRegions.Count > 0)
                            {
                                var availableRegions = await _locationsService.GetAvailableRegionsAsync(
                                    new GetAvailableRegionsParameters { CountryCode = destCountry },
                                    cancellationToken);
                                if (!availableRegions.Any(r => r.RegionCode.Equals(destRegion, StringComparison.OrdinalIgnoreCase)))
                                {
                                    result.Messages.Add(new ResultMessage
                                    {
                                        Message = "We do not ship to the selected state or region. Please choose a different shipping address.",
                                        ResultMessageType = ResultMessageType.Error
                                    });
                                    return result;
                                }
                            }
                        }
                    }
                }

                // ── Phase 1b: Load the basket again, after the handlers, and apply the addresses ──
                // Phase 3 saves them, together with the prices of the country: see InitializeCheckoutAsync.
                fullUpdatedBasket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = fullBasketId }, cancellationToken);
                if (fullUpdatedBasket != null)
                {
                    // Detect address changes before applying (used in Phase 2 for timestamp update)
                    var previousFullShippingCountry = fullUpdatedBasket.ShippingAddress?.CountryCode;
                    addressesChanged = !AddressesEqual(fullUpdatedBasket.BillingAddress, billingAddress) ||
                                       !AddressesEqual(fullUpdatedBasket.ShippingAddress, shippingAddress);
                    shippingCountryChangedFull = !addressSettings.IsSameCountry(previousFullShippingCountry, shippingAddress.CountryCode);

                    // Update basket addresses
                    QuoteBuyer.UseIn(fullUpdatedBasket, existingFullSession);
                    var detailsBefore = DetailsOwner.Read(fullUpdatedBasket, isPickupFullSession);
                    if (AgentBasket.KeepsEmail(fullUpdatedBasket, parameters.IsEmailOfMember))
                    {
                        var emailOfAgent = fullUpdatedBasket.BillingAddress.Email;
                        fullUpdatedBasket.BillingAddress = WithEmail(billingAddress, emailOfAgent);
                        fullUpdatedBasket.ShippingAddress = WithEmail(shippingAddress, emailOfAgent);
                    }
                    else
                    {
                        fullUpdatedBasket.BillingAddress = billingAddress;
                        fullUpdatedBasket.ShippingAddress = shippingAddress;
                    }

                    fullDetailsEmail = DetailsOwner.FindEmail(existingFullSession, detailsBefore, DetailsOwner.Read(fullUpdatedBasket, isPickupFullSession));
                }

                if (fullUpdatedBasket == null || appliedBillingAddress == null || appliedShippingAddress == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // ── Phase 2 (no scope): Business logic — each service manages its own scopes ──

                // Capture totals before recalculation to detect if discounts/taxes changed
                var previousTotal = fullUpdatedBasket.Total;
                var previousDiscount = fullUpdatedBasket.Discount;
                var previousTax = fullUpdatedBasket.Tax;

                // Sync currency outside scope — ExchangeRateCache can create its own scope on cache miss
                var previousFullCurrency = fullUpdatedBasket.Currency;
                var isDraftLockedFull = QuotedBasket.IsQuote(fullUpdatedBasket);
                if (!parameters.PreserveCurrency && !isDraftLockedFull)
                {
                    await basketCalculationService.SyncBasketCurrencyToCountryAsync(fullUpdatedBasket, appliedShippingAddress.CountryCode, cancellationToken);
                }

                var fullCurrencyChanged = !addressSettings.IsSameCurrency(previousFullCurrency, fullUpdatedBasket.Currency);
                if ((shippingCountryChangedFull || fullCurrencyChanged) && !isDraftLockedFull)
                {
                    if (shippingCountryChangedFull)
                    {
                        BasketPricingContextHelper.ClearMarket(fullUpdatedBasket, addressSettings.PricesIncludeTax);
                    }

                    await RefreshBasketLineItemPricesAsync(
                        fullUpdatedBasket,
                        cancellationToken,
                        forceCountryResolution: shippingCountryChangedFull,
                        repriceFrozenLines: true);
                }

                // Recalculate with the new shipping address country (preserving explicit/raw shipping across address saves
                // so multi-warehouse baskets don't fall back to single-basket quotes and falsely strip FreeShipping).
                // Another browser can have changed the basket between delivery and pickup, and then the shipping is of that.
                var isOtherWayOfDelivery = !isDraftLockedFull &&
                    BasketPickup.SetLocation(fullUpdatedBasket, isPickupFullSession ? existingFullSession.SelectedPickupWarehouseId : null);
                var (savedRawShipping, savedRawTaxableShipping) = !isOtherWayOfDelivery
                    ? GetStoredRawShippingOverrides(fullUpdatedBasket)
                    : isPickupFullSession ? (0m, 0m) : (null, null);
                await CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = fullUpdatedBasket,
                    CountryCode = appliedShippingAddress.CountryCode,
                    RegionCode = appliedShippingAddress.CountyState?.RegionCode,
                    ShippingAmountOverride = !shippingCountryChangedFull ? savedRawShipping : null,
                    TaxableShippingAmountOverride = !shippingCountryChangedFull ? savedRawTaxableShipping : null
                }, cancellationToken);

                // Persist checkout session addresses BEFORE refreshing promotional discounts so
                // BuildDiscountContextAsync evaluates shipping/country/warehouse rules against the new destination (H27).
                // From here on an aborted request no longer stops the save of the basket: see InitializeCheckoutAsync.
                var showMarketingOptIn = await IsMarketingBoxShownAsync(cancellationToken);
                await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
                {
                    BasketId = fullUpdatedBasket.Id,
                    Billing = appliedBillingAddress,
                    Shipping = appliedShippingAddress,
                    SameAsBilling = effectiveSameAsBillingFull,
                    AcceptsMarketing = showMarketingOptIn && parameters.AcceptsMarketing,
                    PreserveExistingMarketingPreference = !showMarketingOptIn,
                    HasExplicitMarketingPreference = showMarketingOptIn ? parameters.HasExplicitMarketingPreference : false,
                    PreservePickupShippingAddress = isPickupFullSession,
                    DetailsEmail = fullDetailsEmail
                }, cancellationToken);

                // Refresh promotional discounts (automatic + code) after address changes (skip for draft-locked baskets).
                if (checkoutDiscountService != null && !isDraftLockedFull)
                {
                    var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        fullUpdatedBasket,
                        appliedShippingAddress.CountryCode,
                        !shippingCountryChangedFull ? savedRawShipping : null,
                        !shippingCountryChangedFull ? savedRawTaxableShipping : null,
                        CancellationToken.None);
                    fullUpdatedBasket = refreshResult.ResultObject ?? fullUpdatedBasket;
                    result.Messages.AddRange(refreshResult.Messages
                        .Where(m => m.ResultMessageType != ResultMessageType.Error));
                }

                // Update timestamp if addresses changed OR if totals changed after recalculation
                var totalsChanged = fullUpdatedBasket.Total != previousTotal ||
                                    fullUpdatedBasket.Discount != previousDiscount ||
                                    fullUpdatedBasket.Tax != previousTax;

                if (addressesChanged || totalsChanged)
                {
                    fullUpdatedBasket.DateUpdated = DateTime.UtcNow;
                }

                // ── Phase 3 (scope): Save calculated basket back to DB ──
                await UpdateLoadedBasketAsync(fullUpdatedBasket, CancellationToken.None);

                if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = fullUpdatedBasket;

                await checkoutSessionService.SetCurrentStepAsync(fullUpdatedBasket.Id, CheckoutStep.Shipping, cancellationToken);

                // Publish "After" notification
                await notificationPublisher.PublishAsync(
                    new CheckoutAddressesChangedNotification(fullUpdatedBasket, appliedBillingAddress, appliedShippingAddress, parameters.ShippingSameAsBilling),
                    cancellationToken);

                // Track checkout activity for abandoned cart recovery (creates record on first email capture)
                if (abandonedCheckoutService != null &&
                    !string.IsNullOrWhiteSpace(parameters.Email) &&
                    !AgentBasket.KeepsEmail(fullUpdatedBasket, parameters.IsEmailOfMember))
                {
                    await abandonedCheckoutService.TrackCheckoutActivityAsync(
                        fullUpdatedBasket,
                        parameters.Email,
                        GetMarketingChoice(parameters, showMarketingOptIn),
                        cancellationToken);
                }

                if (GetMarketingChoice(parameters, showMarketingOptIn) is { } marketingChoice)
                {
                    await SaveMarketingChoiceOfOrderAsync(fullUpdatedBasket, marketingChoice, cancellationToken);
                }

                // Create member account if password provided (suppressed in GuestOnly mode unless basket requires an account)
                if (!string.IsNullOrWhiteSpace(parameters.Password) && checkoutMemberService != null && customerService != null)
                {
                    var isGuestOnlyAccountCreationBlocked = false;
                    if (_storeSettingsService != null)
                    {
                        var runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                        if (runtimeSettings.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly)
                        {
                            var hasSubscriptionItems = fullUpdatedBasket.LineItems.Any(IsSubscriptionLineItem);
                            var hasDigitalItems = !hasSubscriptionItems && await BasketHasDigitalProductsAsync(
                                new BasketHasDigitalProductsParameters { Basket = fullUpdatedBasket },
                                cancellationToken);
                            isGuestOnlyAccountCreationBlocked = !hasSubscriptionItems && !hasDigitalItems;
                        }
                    }

                    if (isGuestOnlyAccountCreationBlocked)
                    {
                        logger.LogDebug(
                            "Skipped checkout member account creation for basket {BasketId} because GuestCheckoutPolicy is GuestOnly.",
                            fullUpdatedBasket.Id);
                    }
                    else
                    {
                        try
                        {
                            var existingCustomer = await customerService.GetByEmailAsync(parameters.Email, cancellationToken);
                            // The unpaid invoice of this very checkout (created when an embedded card form loaded) is
                            // not prior history; every other invoice and any payment record still blocks.
                            if (existingCustomer != null &&
                                !existingCustomer.MemberKey.HasValue &&
                                await customerService.HasCustomerHistoryOutsideCheckoutAsync(existingCustomer.Id, fullUpdatedBasket.Id, cancellationToken))
                            {
                                logger.LogWarning(
                                    "Blocked unverified checkout account creation/linking for email {Email} because an unlinked guest customer record ({CustomerId}) has existing history.",
                                    parameters.Email, existingCustomer.Id);
                                await checkoutMemberService.SendAccountLinkAsync(parameters.Email, cancellationToken);
                                result.AddWarningMessage(await GetAccountNotCreatedMessageAsync(checkoutMemberService, cancellationToken));
                            }
                            else
                            {
                                var memberKey = await checkoutMemberService.CreateMemberAsync(
                                    new CreateCheckoutMemberParameters
                                    {
                                        Email = parameters.Email,
                                        Password = parameters.Password,
                                        Name = appliedBillingAddress.Name ?? parameters.Email,
                                        CheckoutBasketId = fullUpdatedBasket.Id
                                    }, cancellationToken);

                                if (memberKey.HasValue)
                                {
                                    // Get or create customer and link to member only when no prior history exists (TOCTOU guard)
                                    var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
                                    {
                                        Email = parameters.Email
                                    }, cancellationToken);

                                    // The record of an address that is only almost the same is somebody else's
                                    if (customer is { MemberKey: null } && EmailAddressMatch.IsSame(customer.Email, parameters.Email))
                                    {
                                        if (await customerService.HasCustomerHistoryOutsideCheckoutAsync(customer.Id, fullUpdatedBasket.Id, cancellationToken))
                                        {
                                            logger.LogWarning(
                                                "Blocked linking member {MemberKey} to unlinked guest customer {CustomerId} for email {Email} because the customer record has existing history.",
                                                memberKey, customer.Id, parameters.Email);
                                        }
                                        else
                                        {
                                            await customerService.UpdateAsync(new UpdateCustomerParameters
                                            {
                                                Id = customer.Id,
                                                MemberKey = memberKey
                                            }, cancellationToken);
                                            customer.MemberKey = memberKey;
                                            logger.LogInformation("Created member account and linked to customer {CustomerId} for email {Email}",
                                                customer.Id, parameters.Email);
                                        }
                                    }

                                    if (customer != null &&
                                        customer.MemberKey == memberKey &&
                                        !AgentBasket.IsAgentBasket(fullUpdatedBasket) && // Linked when they start to pay
                                        fullUpdatedBasket.CustomerId != customer.Id)
                                    {
                                        fullUpdatedBasket.CustomerId = customer.Id;
                                        await SaveBasketAsync(new SaveBasketParameters { Basket = fullUpdatedBasket }, cancellationToken);
                                    }
                                }
                                else
                                {
                                    await checkoutMemberService.SendAccountLinkAsync(parameters.Email, cancellationToken);
                                    result.AddWarningMessage(await GetAccountNotCreatedMessageAsync(checkoutMemberService, cancellationToken));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // Log and surface a non-enumerating warning without failing optional account creation (M30)
                            logger.LogWarning(ex, "Failed to create member account for {Email} during checkout", parameters.Email);
                            result.AddWarningMessage("We could not create a new account right now. You can continue as a guest.");
                        }
                    }
                }

                if (!isDraftLockedFull)
                {
                    await SyncUnpaidCheckoutInvoiceAddressesAsync(fullUpdatedBasket, cancellationToken);
                }

                result.ResultObject = fullUpdatedBasket;
                return result;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < fullMaxRetries - 1)
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} was modified concurrently during SaveAddressesAsync (attempt {Attempt}). Retrying.",
                        fullBasketId, attempt + 1);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in SaveAddressesAsync.",
                    fullBasketId, fullMaxRetries);
                throw;
            }
            catch (DbUpdateException ex) when (IsTransientSqliteLockException(ex))
            {
                if (attempt < fullMaxRetries - 1)
                {
                    var delay = GetSqliteLockRetryDelay(attempt);
                    logger.LogWarning(ex,
                        "Basket {BasketId} hit SQLite lock during SaveAddressesAsync (attempt {Attempt}). Retrying in {DelayMs}ms.",
                        fullBasketId, attempt + 1, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} SQLite lock persisted after {MaxRetries} attempts in SaveAddressesAsync.",
                    fullBasketId, fullMaxRetries);
                throw;
            }
        }

        return result;
    }

    private static Locality.Models.Address WithEmail(Locality.Models.Address address, string? email)
    {
        var copy = new Locality.Models.Address();
        CopyAddress(address, copy);
        copy.Email = email;
        return copy;
    }

    private Locality.Models.Address MapDtoToAddress(AddressDto dto)
    {
        var address = addressFactory.CreateAddress(
            dto.Name,
            dto.AddressOne,
            dto.AddressTwo,
            dto.TownCity,
            dto.PostalCode,
            dto.CountryCode,
            dto.CountyState,
            dto.RegionCode,
            dto.Company,
            dto.Phone,
            dto.Email);
        address.Country = dto.Country;
        return address;
    }

    /// <inheritdoc />
    public async Task SaveBasketAsync(SaveBasketParameters parameters, CancellationToken cancellationToken = default) =>
        await SaveBasketAsync(parameters.Basket, canSaveAsync: null, cancellationToken);

    /// <summary>
    /// Saves a basket that <see cref="GetBasketByIdAsync"/> loaded. Its <see cref="Basket.ConcurrencyStamp"/> must still be
    /// the loaded one: that is how a change by another request is noticed.
    /// </summary>
    private async Task UpdateLoadedBasketAsync(Basket basket, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            db.Baskets.Update(basket);
            basket.ConcurrencyStamp = Guid.NewGuid().ToString();
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    /// <summary>
    /// Saves a basket, unless <paramref name="canSaveAsync"/>, which runs first in the same transaction, says no.
    /// </summary>
    /// <returns>Whether the basket was saved.</returns>
    private async Task<bool> SaveBasketAsync(
        Basket basket,
        Func<MerchelloDbContext, Task<bool>>? canSaveAsync,
        CancellationToken cancellationToken)
    {
        basket.StoreId ??= storeContext?.GetStampStoreId();
        if (!QuotedBasket.IsQuote(basket))
        {
            orderAttributionService?.ApplyToBasket(basket);
        }
        var basketCreated = false;

        try
        {
            var isInserting = false;
            try
            {
                if (!await TrySaveAsync())
                {
                    return false;
                }
            }
            catch (DbUpdateException ex) when (isInserting && ex is not DbUpdateConcurrencyException && !TransientDatabaseRetry.IsTransient(ex))
            {
                if (!await ExistsAsync())
                {
                    throw;
                }

                // Two requests added the same new basket. For the caller that is a change like any other.
                throw new DbUpdateConcurrencyException($"Basket {basket.Id} was added by another request at the same moment.", ex);
            }

            async Task<bool> TrySaveAsync()
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var isSaved = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    if (canSaveAsync != null && !await canSaveAsync(db))
                    {
                        return false;
                    }

                    var freshBasket = await db.Baskets.FirstOrDefaultAsync(b => b.Id == basket.Id, cancellationToken);
                    if (freshBasket != null)
                    {
                        if (!string.IsNullOrEmpty(freshBasket.ConcurrencyStamp) &&
                            !string.Equals(freshBasket.ConcurrencyStamp, basket.ConcurrencyStamp, StringComparison.Ordinal))
                        {
                            throw new DbUpdateConcurrencyException(
                                $"Basket {basket.Id} was modified concurrently. Expected concurrency stamp '{basket.ConcurrencyStamp}', found '{freshBasket.ConcurrencyStamp}'.");
                        }

                        db.Entry(freshBasket).CurrentValues.SetValues(basket);
                        freshBasket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        basket.ConcurrencyStamp = freshBasket.ConcurrencyStamp;
                    }
                    else
                    {
                        isInserting = true;
                        await AddNewBasketAsync(db, basket, cancellationToken);
                        basketCreated = true;
                    }

                    return true;
                });
                scope.Complete();
                return isSaved;
            }

            async Task<bool> ExistsAsync()
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var exists = await scope.ExecuteWithContextAsync(db => db.Baskets.AnyAsync(b => b.Id == basket.Id, cancellationToken));
                scope.Complete();
                return exists;
            }

            if (basketCreated)
            {
                await notificationPublisher.PublishAsync(
                    new BasketCreatedNotification(basket),
                    cancellationToken);
            }

            // Update per-request cache
            if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Evict stale per-request cached basket so callers that catch and reload read fresh DB state
            httpContextAccessor.HttpContext?.Items.Remove(BasketCacheKey);
            logger.LogWarning(ex, "Basket {BasketId} was modified concurrently in SaveBasketAsync.", basket.Id);
            throw;
        }
    }

    private static bool IsStored(Basket basket) => !string.IsNullOrEmpty(basket.ConcurrencyStamp);

    /// <summary>
    /// The only way a basket is added. One that was stored before is gone because it was paid, merged or cleared, and must
    /// not come back: the shopper could order it twice.
    /// </summary>
    private static async Task AddNewBasketAsync(MerchelloDbContext db, Basket basket, CancellationToken cancellationToken)
    {
        if (IsStored(basket))
        {
            throw new DbUpdateConcurrencyException($"Basket {basket.Id} does not exist any more.");
        }

        basket.ConcurrencyStamp = Guid.NewGuid().ToString();
        db.Baskets.Add(basket);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            basket.ConcurrencyStamp = string.Empty; // Still a new one when it is saved again
            throw;
        }
    }

    private static bool UpdateAddressFromDto(Locality.Models.Address address, AddressDto dto)
    {
        var changed = false;

        if (!string.IsNullOrEmpty(dto.Name)) { address.Name = dto.Name; changed = true; }
        if (!string.IsNullOrEmpty(dto.Company)) { address.Company = dto.Company; changed = true; }
        if (!string.IsNullOrEmpty(dto.AddressOne)) { address.AddressOne = dto.AddressOne; changed = true; }
        if (dto.AddressTwo != null) { address.AddressTwo = dto.AddressTwo; changed = true; }
        if (!string.IsNullOrEmpty(dto.TownCity)) { address.TownCity = dto.TownCity; changed = true; }
        if (!string.IsNullOrEmpty(dto.PostalCode)) { address.PostalCode = dto.PostalCode; changed = true; }
        if (!string.IsNullOrEmpty(dto.Country)) { address.Country = dto.Country; changed = true; }
        if (!string.IsNullOrEmpty(dto.CountryCode)) { address.CountryCode = dto.CountryCode; changed = true; }
        if (!string.IsNullOrEmpty(dto.Phone)) { address.Phone = dto.Phone; changed = true; }

        if (!string.IsNullOrEmpty(dto.CountyState) || !string.IsNullOrEmpty(dto.RegionCode))
        {
            address.CountyState ??= new Locality.Models.CountyState();
            if (!string.IsNullOrEmpty(dto.CountyState)) { address.CountyState.Name = dto.CountyState; changed = true; }
            if (!string.IsNullOrEmpty(dto.RegionCode)) { address.CountyState.RegionCode = dto.RegionCode; changed = true; }
            else if (!string.IsNullOrEmpty(dto.CountyState) && string.IsNullOrEmpty(address.CountyState.RegionCode))
            {
                address.CountyState.RegionCode = dto.CountyState;
                changed = true;
            }
        }

        return changed;
    }

    private static void CopyAddress(Locality.Models.Address source, Locality.Models.Address target)
    {
        target.Name = source.Name;
        target.Company = source.Company;
        target.AddressOne = source.AddressOne;
        target.AddressTwo = source.AddressTwo;
        target.TownCity = source.TownCity;
        target.PostalCode = source.PostalCode;
        target.Country = source.Country;
        target.CountryCode = source.CountryCode;
        target.Phone = source.Phone;
        target.Email = source.Email;

        if (source.CountyState != null)
        {
            target.CountyState ??= new Locality.Models.CountyState();
            target.CountyState.Name = source.CountyState.Name;
            target.CountyState.RegionCode = source.CountyState.RegionCode;
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> SaveShippingSelectionsAsync(
        SaveShippingSelectionsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basketId = parameters.Basket.Id;
        var session = parameters.Session;
        var selections = parameters.Selections;
        var deliveryDates = parameters.DeliveryDates;

        const int maxRetries = 3;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            Basket? updatedBasket = null;
            Dictionary<Guid, string> finalSelections = new(selections);
            var earlyResult = new CrudResult<Basket>();

            try
            {
                // ── Phase 1 (scope): Load basket from DB ──
                // Services called in Phase 2 (GetOrderGroupsAsync, CalculateBasketAsync, etc.)
                // create their own EFCoreScopes. Keeping them outside this scope avoids nesting.
                {
                    using var loadScope = efCoreScopeProvider.CreateScope();
                    await loadScope.ExecuteWithContextAsync<bool>(async db =>
                    {
                        updatedBasket = await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken);
                        return updatedBasket != null;
                    });
                    loadScope.Complete();
                }

                if (updatedBasket == null)
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return earlyResult;
                }

                QuoteBuyer.UseIn(updatedBasket, session);

                // ── Phase 2 (no scope): Business logic — each service manages its own scopes ──

                // Publish "Before" notification - handlers can cancel or modify selections
                var changingNotification = new ShippingSelectionChangingNotification(
                    updatedBasket, new Dictionary<Guid, string>(selections));

                if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        Message = changingNotification.CancelReason ?? "Shipping selection change cancelled",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return earlyResult;
                }

                // Use potentially modified selections from handlers
                finalSelections = changingNotification.ShippingSelections;

                // Check if shipping selections actually changed to avoid phantom invoice creation
                // When the same selections are re-submitted, we don't want to invalidate existing unpaid invoices
                var selectionsChanged = !ShippingSelectionsEqual(session.SelectedShippingOptions, finalSelections);

                // Capture totals before recalculation to detect if discounts/taxes changed
                var previousTotal = updatedBasket.Total;
                var previousDiscount = updatedBasket.Discount;
                var previousTax = updatedBasket.Tax;
                var previousShipping = updatedBasket.Shipping;

                // Use a full working session copy during the attempt so retries do not leak partial mutations
                // and fields like AppliedGiftCards, StashedShippingAddress, order notes, and payment selection stay intact.
                var workingSession = CheckoutSessionService.CloneCheckoutSession(session);
                workingSession.SelectedShippingOptions = new Dictionary<Guid, string>(finalSelections);
                workingSession.SelectedDeliveryDates = deliveryDates != null
                    ? new Dictionary<Guid, DateTime>(deliveryDates)
                    : new Dictionary<Guid, DateTime>(session.SelectedDeliveryDates);
                workingSession.QuotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>(session.QuotedShippingCosts);

                // Draft-locked baskets carry a merchant-quoted shipping amount and fulfillment address.
                // Never allow switching fulfillment mode to Local Pickup via shipping selection keys.
                var isDraftLockedShippingBasket = QuotedBasket.IsQuote(updatedBasket);
                if (isDraftLockedShippingBasket && finalSelections.Values.Any(SelectionKeyExtensions.IsLocalPickup))
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        ResultMessageType = ResultMessageType.Error,
                        Message = "This checkout session is locked to a quoted draft order. Local pickup cannot be selected."
                    });
                    return earlyResult;
                }

                // Detect pickup selection keys so pickup location switches keep session mode, warehouse ID, and tax jurisdiction aligned.
                // Validate AllowLocalPickup up front and defer mutating updatedBasket.ShippingAddress until group validation succeeds.
                Guid? selectedPickupWarehouseId = null;
                var hasInvalidPickupSelection = false;
                foreach (var selVal in finalSelections.Values)
                {
                    if (SelectionKeyExtensions.IsLocalPickup(selVal))
                    {
                        if (SelectionKeyExtensions.TryParseLocalPickup(selVal, out var parsedPickupWhId))
                        {
                            selectedPickupWarehouseId = parsedPickupWhId;
                            break;
                        }

                        hasInvalidPickupSelection = true;
                        break;
                    }
                }

                if (hasInvalidPickupSelection)
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        ResultMessageType = ResultMessageType.Error,
                        Message = "Selected pickup location is not available for local pickup."
                    });
                    return earlyResult;
                }

                Address? resolvedPickupShippingAddress = null;
                if (selectedPickupWarehouseId.HasValue)
                {
                    var pickupWarehouse = await warehouseService.GetWarehouseByIdAsync(selectedPickupWarehouseId.Value, cancellationToken);
                    if (pickupWarehouse == null || !pickupWarehouse.AllowLocalPickup)
                    {
                        earlyResult.Messages.Add(new ResultMessage
                        {
                            ResultMessageType = ResultMessageType.Error,
                            Message = "Selected pickup location is not available for local pickup."
                        });
                        return earlyResult;
                    }

                    workingSession.FulfillmentMode = "pickup";
                    workingSession.SelectedPickupWarehouseId = selectedPickupWarehouseId.Value;
                    workingSession.ShippingSameAsBilling = false;

                    resolvedPickupShippingAddress = BuildPickupShippingAddress(pickupWarehouse.Address, workingSession.BillingAddress);
                    workingSession.ShippingAddress = resolvedPickupShippingAddress;
                }

                // Get order groups with the new selections to calculate shipping costs
                var groupingResult = await GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = updatedBasket,
                        Session = workingSession
                    },
                    cancellationToken);

                if (groupingResult.Errors.Count > 0)
                {
                    foreach (var error in groupingResult.Errors)
                    {
                        earlyResult.Messages.Add(new ResultMessage { Message = error, ResultMessageType = ResultMessageType.Error });
                    }
                    return earlyResult;
                }

                // Reject pickup selections on digital-only baskets (Groups.Count == 0) or when no group resolved to the requested pickup warehouse
                if (selectedPickupWarehouseId.HasValue)
                {
                    var resolvedPickupGroup = groupingResult.Groups.Count > 0 &&
                        groupingResult.Groups.Any(g =>
                            SelectionKeyExtensions.TryParseLocalPickup(g.SelectedShippingOptionId, out var resolvedGroupWhId) &&
                            resolvedGroupWhId == selectedPickupWarehouseId.Value);

                    if (!resolvedPickupGroup)
                    {
                        earlyResult.Messages.Add(new ResultMessage
                        {
                            ResultMessageType = ResultMessageType.Error,
                            Message = "Selected pickup location is not available for this order."
                        });
                        return earlyResult;
                    }
                }

                if (!groupingResult.Success)
                {
                    return earlyResult;
                }

                // Calculate total shipping cost from selected options, validate delivery dates & surcharges (H22), and store quoted costs
                decimal totalShipping = 0;
                decimal taxableShipping = 0;
                var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var basketFingerprint = QuotedShippingCost.ComputeBasketFingerprint(updatedBasket, workingSession.ShippingAddress);
                var quotedCosts = workingSession.QuotedShippingCosts;
                var newQuotedCosts = new Dictionary<Guid, QuotedShippingCost>();
                List<ShippingCharge> shippingCharges = [];
                var cleanedDeliveryDates = new Dictionary<Guid, DateTime>();
                var utcNow = DateTime.UtcNow;
                var optionUnavailable = false;
                string? deliveryDateError = null;
                foreach (var group in groupingResult.Groups)
                {
                    if (!string.IsNullOrEmpty(group.SelectedShippingOptionId))
                    {
                        var selectedOption = group.AvailableShippingOptions
                            .FirstOrDefault(o => o.SelectionKey == group.SelectedShippingOptionId);

                        if (selectedOption != null)
                        {
                            // Only honor server-stored quotes matching the exact selection key,
                            // non-expired, and matching basket contents & shipping destination.
                            // Take the lower of quoted vs live: customer never pays more than quoted,
                            // but also benefits from any rate decrease.
                            var quote = new QuotedShippingCost(
                                Math.Max(0m, selectedOption.Cost),
                                DateTime.UtcNow,
                                selectedOption.SelectionKey,
                                basketFingerprint).KeepLowerPriceOf(quotedCosts.GetValueOrDefault(group.GroupId));
                            var costToCharge = quote.Cost;
                            if (costToCharge < selectedOption.Cost)
                            {
                                var effectiveStoreCurrency = (await GetEffectiveSettingsAsync(cancellationToken)).StoreCurrencyCode;
                                var smallestUnit = 1m / (decimal)Math.Pow(10, currencyService.GetDecimalPlaces(effectiveStoreCurrency));
                                if (Math.Abs(selectedOption.Cost - costToCharge) > smallestUnit)
                                {
                                    logger.LogWarning(
                                        "Shipping rate adjusted for group {GroupId}: quoted {QuotedCost}, live {LiveCost}, charged {ChargedCost}",
                                        group.GroupId, quote.Cost, selectedOption.Cost, costToCharge);
                                }
                            }

                            var deliveryDateSurcharge = 0m;
                            if (workingSession.SelectedDeliveryDates.TryGetValue(group.GroupId, out var requestedDate))
                            {
                                if (selectedOption.AllowsDeliveryDateSelection)
                                {
                                    var validationError = ShippingOptionInfo.ValidateDeliveryDate(selectedOption, requestedDate, utcNow);
                                    if (validationError != null)
                                    {
                                        deliveryDateError = validationError;
                                        break;
                                    }

                                    var dateAnswer = await ProviderDeliveryDateCheck.AskAsync(
                                        shippingProviderManager,
                                        new ProviderDeliveryDateQuestion
                                        {
                                            Basket = updatedBasket,
                                            Session = workingSession,
                                            GroupId = group.GroupId,
                                            Option = selectedOption,
                                            Date = requestedDate.Date,
                                            StoreCurrencyCode = (await GetEffectiveSettingsAsync(cancellationToken)).StoreCurrencyCode,
                                            BasketFingerprint = basketFingerprint
                                        },
                                        _settings,
                                        logger,
                                        cancellationToken);
                                    if (!dateAnswer.IsKnown)
                                    {
                                        deliveryDateError = ProviderDeliveryDateAnswer.UnknownMessage;
                                        break;
                                    }

                                    if (!dateAnswer.IsAvailable)
                                    {
                                        deliveryDateError = $"The requested delivery date ({requestedDate:yyyy-MM-dd}) is no longer available.";
                                        break;
                                    }

                                    deliveryDateSurcharge = dateAnswer.Surcharge;
                                    cleanedDeliveryDates[group.GroupId] = requestedDate.Date;
                                }
                                // If the selected option does not allow delivery date selection, silently prune stale date.
                            }

                            totalShipping += costToCharge + deliveryDateSurcharge;
                            var ratesIncludeTax = await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                                selectedOption.ProviderKey,
                                providerRatesIncludeTaxCache,
                                cancellationToken);
                            if (!ratesIncludeTax)
                            {
                                taxableShipping += costToCharge + deliveryDateSurcharge;
                            }

                            shippingCharges.Add(new ShippingCharge(costToCharge, ratesIncludeTax));
                            if (deliveryDateSurcharge > 0m)
                            {
                                shippingCharges.Add(new ShippingCharge(deliveryDateSurcharge, ratesIncludeTax));
                            }

                            newQuotedCosts[group.GroupId] = quote with
                            {
                                RatesIncludeTax = ratesIncludeTax,
                                DeliveryDate = cleanedDeliveryDates.TryGetValue(group.GroupId, out var acceptedDate) ? acceptedDate : null,
                                DeliveryDateSurcharge = cleanedDeliveryDates.ContainsKey(group.GroupId) ? deliveryDateSurcharge : null
                            };
                        }
                        else
                        {
                            optionUnavailable = true;
                            break;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(deliveryDateError))
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        ResultMessageType = ResultMessageType.Error,
                        Message = deliveryDateError
                    });
                    return earlyResult;
                }

                if (optionUnavailable)
                {
                    earlyResult.Messages.Add(new ResultMessage
                    {
                        ResultMessageType = ResultMessageType.Error,
                        Message = "Selected shipping option is no longer available. Please reselect shipping."
                    });
                    return earlyResult;
                }

                var deliveryDatesChanged = !DeliveryDatesEqual(session.SelectedDeliveryDates, cleanedDeliveryDates);

                // Apply validated pickup shipping address to updatedBasket ONLY after all group & option validations succeed
                if (selectedPickupWarehouseId.HasValue && resolvedPickupShippingAddress != null)
                {
                    updatedBasket.ShippingAddress = resolvedPickupShippingAddress;
                }

                // Persist/clear pickup origin warehouse on basket protected metadata so every recalculation path
                // (discount refresh, address save, express checkout) uses the exact same tax origin as invoice creation.
                if (BasketPickup.SetLocation(updatedBasket, selectedPickupWarehouseId) && selectedPickupWarehouseId == null)
                {
                    // Another browser chose to collect the basket. This one has it delivered.
                    updatedBasket.ShippingAddress = BillingAddressBox.Copy(workingSession.ShippingAddress);
                }

                // Recalculate totals with the selected shipping amount (preserving quoted draft shipping on draft-locked baskets)
                var effectiveShippingAmountForCalc = isDraftLockedShippingBasket
                    ? (QuotedBasket.GetShippingAmount(updatedBasket) ?? totalShipping)
                    : totalShipping;
                var effectiveTaxableShippingForCalc = isDraftLockedShippingBasket
                    ? effectiveShippingAmountForCalc
                    : taxableShipping;
                await CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = updatedBasket,
                    CountryCode = workingSession.ShippingAddress.CountryCode,
                    RegionCode = workingSession.ShippingAddress.CountyState?.RegionCode,
                    ShippingAmountOverride = effectiveShippingAmountForCalc,
                    TaxableShippingAmountOverride = effectiveTaxableShippingForCalc,
                    ShippingCharges = shippingCharges,
                    OriginWarehouseIdOverride = selectedPickupWarehouseId
                }, cancellationToken);

                if (selectedPickupWarehouseId.HasValue)
                {
                    await checkoutSessionService.SaveFulfillmentModeAsync(
                        updatedBasket.Id,
                        "pickup",
                        selectedPickupWarehouseId.Value,
                        resolvedPickupShippingAddress,
                        cancellationToken);
                }

                // Persist shipping selections, cleaned delivery dates, and quoted costs BEFORE refreshing promotional discounts
                // so BuildDiscountContextAsync evaluates free-shipping and warehouse rules against the new selections.
                await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
                {
                    BasketId = updatedBasket.Id,
                    Selections = finalSelections,
                    DeliveryDates = cleanedDeliveryDates,
                    QuotedCosts = newQuotedCosts
                }, cancellationToken);

                // Refresh promotional discounts (shipping changes can invalidate code/auto discounts).
                if (checkoutDiscountService != null)
                {
                    var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        updatedBasket,
                        workingSession.ShippingAddress.CountryCode,
                        totalShipping,
                        taxableShipping,
                        cancellationToken);
                    updatedBasket = refreshResult.ResultObject ?? updatedBasket;
                    earlyResult.Messages.AddRange(refreshResult.Messages
                        .Where(m => m.ResultMessageType != ResultMessageType.Error));
                }

                // Update timestamp if selections/dates changed OR if totals changed after recalculation
                // This ensures invoice dedup creates a new invoice when shipping/discounts/taxes change
                var totalsChanged = updatedBasket.Total != previousTotal ||
                                    updatedBasket.Discount != previousDiscount ||
                                    updatedBasket.Tax != previousTax ||
                                    updatedBasket.Shipping != previousShipping;

                if (selectionsChanged || deliveryDatesChanged || totalsChanged)
                {
                    updatedBasket.DateUpdated = DateTime.UtcNow;
                }

                // ── Phase 3 (scope): Save calculated basket back to DB ──
                {
                    using var saveScope = efCoreScopeProvider.CreateScope();
                    await saveScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        db.Baskets.Update(updatedBasket);
                        updatedBasket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    saveScope.Complete();
                }

                if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;

                // Update caller's session reference after commit
                if (selectedPickupWarehouseId.HasValue)
                {
                    session.FulfillmentMode = "pickup";
                    session.SelectedPickupWarehouseId = selectedPickupWarehouseId.Value;
                    session.ShippingSameAsBilling = false;
                    if (resolvedPickupShippingAddress != null)
                    {
                        session.ShippingAddress = resolvedPickupShippingAddress;
                    }
                }
                session.SelectedShippingOptions = finalSelections;
                session.SelectedDeliveryDates = cleanedDeliveryDates;
                session.QuotedShippingCosts = newQuotedCosts;

                // Set checkout step to Payment
                await checkoutSessionService.SetCurrentStepAsync(updatedBasket.Id, CheckoutStep.Payment, cancellationToken);

                // Publish "After" notification
                await notificationPublisher.PublishAsync(
                    new ShippingSelectionChangedNotification(updatedBasket, finalSelections),
                    cancellationToken);

                // Track checkout activity for abandoned cart recovery
                if (abandonedCheckoutService != null)
                {
                    await abandonedCheckoutService.TrackCheckoutActivityAsync(updatedBasket.Id, cancellationToken);
                }

                earlyResult.ResultObject = updatedBasket;
                return earlyResult;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} was modified concurrently during SaveShippingSelectionsAsync (attempt {Attempt}). Retrying.",
                        basketId, attempt + 1);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in SaveShippingSelectionsAsync.",
                    basketId, maxRetries);
                throw;
            }
        }

        return new CrudResult<Basket>();
    }

    // Order Confirmation Methods

    /// <inheritdoc />
    public Task<OrderConfirmationDto?> GetOrderConfirmationAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
        => orderConfirmationService.GetOrderConfirmationAsync(invoiceId, cancellationToken);

    // Single-page checkout methods

    /// <inheritdoc />
    public async Task<CrudResult<InitializeCheckoutResult>> InitializeCheckoutAsync(
        InitializeCheckoutParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<InitializeCheckoutResult>();

        // Validate country code
        if (string.IsNullOrWhiteSpace(parameters.CountryCode))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var requestBasket = parameters.Basket;
        if (requestBasket == null || requestBasket.Id == Guid.Empty)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Basket not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var basketId = requestBasket.Id;

        // Populate IsDigital / IsPhysicalProduct metadata on line items.
        // Do NOT block unauthenticated guests during InitializeCheckout: guests must be able to load
        // checkout, view totals, and sign in or create an account before payment. Digital auth is enforced at payment time.
        _ = await BasketHasDigitalProductsAsync(
            new BasketHasDigitalProductsParameters { Basket = requestBasket },
            cancellationToken);

        const int maxRetries = 3;
        Basket? updatedBasket = null;
        CheckoutSession? session = await BasketPickup.GetSessionAsync(checkoutSessionService, requestBasket, cancellationToken);
        var isPickup = session != null && !QuotedBasket.IsQuote(requestBasket) && BasketPickup.IsChosenIn(session);
        var destination = parameters;
        (Address Billing, Address Delivery)? detailsBeforeInit = null;
        OrderGroupingResult? groupingResult = null;
        Dictionary<Guid, string> finalSelections = [];
        decimal combinedShippingTotal = 0;
        var shippingAutoSelected = false;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                result.Messages.Clear();

                // ── Phase 1: Load basket, patch country/region on existing addresses ──
                // Not saved yet: a basket with the new country and the prices of the old one would keep those prices when
                // this request is aborted, because the next request sees no change. Phase 3 saves both together.
                // Services called in Phase 2 (CalculateBasketAsync, GetOrderGroupsAsync, etc.)
                // create their own EFCoreScopes internally. Nesting them inside a parent scope
                // causes "The Scope being disposed is not the Ambient Scope" errors. Splitting
                // into separate scope phases avoids this.
                var shippingCountryChangedInit = false;
                var usesDeliveryAddressForBilling = false;
                var effectiveSettingsInit = await GetEffectiveSettingsAsync(cancellationToken);
                updatedBasket = await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, cancellationToken);
                if (updatedBasket != null)
                {
                    if (!parameters.IsPreview)
                    {
                        QuoteBuyer.UseIn(updatedBasket, session);
                        updatedBasket.DateUpdated = DateTime.UtcNow;
                    }

                    var countryBefore = updatedBasket.ShippingAddress.CountryCode;
                    if (session != null)
                    {
                        BasketPickup.UseChoiceOf(session, updatedBasket);
                    }

                    if (isPickup && !string.IsNullOrWhiteSpace(updatedBasket.ShippingAddress.CountryCode))
                    {
                        // The order is collected where the location is, whatever country the page starts with
                        destination = CreateDestinationOf(updatedBasket.ShippingAddress, parameters);
                    }

                    detailsBeforeInit = DetailsOwner.Read(updatedBasket, isPickup);

                    // Before the new destination is on the delivery address only
                    usesDeliveryAddressForBilling = session != null &&
                        BillingAddressBox.IsTicked(session, updatedBasket.BillingAddress, updatedBasket.ShippingAddress);
                    shippingCountryChangedInit = ApplyDestination(updatedBasket, destination, effectiveSettingsInit) ||
                        !effectiveSettingsInit.IsSameCountry(countryBefore, updatedBasket.ShippingAddress.CountryCode);
                }

                if (updatedBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // ── Phase 2 (no scope): Business logic — each service manages its own scopes ──

                // Sync currency OUTSIDE Phase 1 scope — ExchangeRateCache.GetRateAsync()
                // can create its own EFCoreScope on cache miss, which would nest if called
                // inside the load scope. Currency fields are saved in Phase 3.
                var isDraftLockedInit = QuotedBasket.IsQuote(updatedBasket);
                var previousInitCurrency = updatedBasket.Currency;
                if (!isDraftLockedInit)
                {
                    await basketCalculationService.SyncBasketCurrencyToCountryAsync(updatedBasket, destination.CountryCode, cancellationToken);
                }

                var initCurrencyChanged = !effectiveSettingsInit.IsSameCurrency(previousInitCurrency, updatedBasket.Currency);
                if (!isDraftLockedInit && (shippingCountryChangedInit || initCurrencyChanged))
                {
                    if (shippingCountryChangedInit)
                    {
                        BasketPricingContextHelper.ClearMarket(updatedBasket, effectiveSettingsInit.PricesIncludeTax);
                    }

                    await RefreshBasketLineItemPricesAsync(
                        updatedBasket,
                        cancellationToken,
                        forceCountryResolution: shippingCountryChangedInit,
                        repriceFrozenLines: true);
                }

                // Calculate basket subtotal/tax with shipping country (skip redundant quote fetch before grouping).
                // Use raw pre-VAT-adjustment shipping when available so preliminary calculation never compounds.
                var (preliminaryRawShipping, preliminaryRawTaxableShipping) = GetStoredRawShippingOverrides(updatedBasket);
                await CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = updatedBasket,
                    CountryCode = destination.CountryCode,
                    ShippingAmountOverride = preliminaryRawShipping ?? updatedBasket.Shipping,
                    TaxableShippingAmountOverride = preliminaryRawTaxableShipping
                }, cancellationToken);

                // Get or create checkout session (no EFCoreScope)
                session = await checkoutSessionService.GetSessionAsync(updatedBasket.Id, cancellationToken);
                session.ShippingAddress = updatedBasket.ShippingAddress;

                // Get order groups with shipping options
                groupingResult = await GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = updatedBasket,
                        Session = session
                    },
                    cancellationToken);

                // If there are no valid shipping groups at all (complete failure), add to result messages
                // but continue processing to return the basket with errors for the frontend
                if (!groupingResult.Success && groupingResult.Groups.Count == 0)
                {
                    foreach (var error in groupingResult.Errors)
                    {
                        result.Messages.Add(new ResultMessage { Message = error, ResultMessageType = ResultMessageType.Error });
                    }
                }

                // Determine shipping selections: restore previous selections if valid, otherwise auto-select
                finalSelections = new Dictionary<Guid, string>();
                combinedShippingTotal = 0;
                var taxableShippingTotal = 0m;
                shippingAutoSelected = false;
                var quotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>();

                if (groupingResult.Groups.Count > 0)
                {
                    // First, try to validate and restore previous selections from frontend
                    var validPreviousSelections = ShippingAutoSelector.ValidatePreviousSelections(
                        groupingResult.Groups,
                        parameters.PreviousShippingSelections);

                    // Start with valid previous selections
                    foreach (var selection in validPreviousSelections)
                    {
                        finalSelections[selection.Key] = selection.Value;
                    }

                    // For groups without a valid previous selection, auto-select using configured strategy
                    if (parameters.AutoSelectShipping)
                    {
                        var groupsNeedingAutoSelect = groupingResult.Groups
                            .Where(g => !finalSelections.ContainsKey(g.GroupId))
                            .ToList();

                        if (groupsNeedingAutoSelect.Count > 0)
                        {
                            var strategy = ParseAutoSelectStrategy(_settings.ShippingAutoSelectStrategy);

                            var autoSelectedOptions = ShippingAutoSelector.SelectOptions(
                                groupsNeedingAutoSelect,
                                strategy);

                            foreach (var selection in autoSelectedOptions)
                            {
                                finalSelections[selection.Key] = selection.Value;
                            }

                            // Only mark as auto-selected if we actually auto-selected (not restored)
                            shippingAutoSelected = autoSelectedOptions.Count > 0 && validPreviousSelections.Count == 0;
                        }
                    }

                    // Apply all selections to groups
                    ShippingAutoSelector.ApplySelectionsToGroups(groupingResult.Groups, finalSelections);

                    // Calculate combined shipping total, taxable shipping total, and quote protection snapshots
                    var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    var basketFingerprint = QuotedShippingCost.ComputeBasketFingerprint(updatedBasket, updatedBasket.ShippingAddress);
                    foreach (var group in groupingResult.Groups)
                    {
                        if (!finalSelections.TryGetValue(group.GroupId, out var selectionKey))
                        {
                            continue;
                        }

                        var selectedOption = group.AvailableShippingOptions
                            .FirstOrDefault(o => o.SelectionKey == selectionKey);
                        if (selectedOption == null)
                        {
                            continue;
                        }

                        var ratesIncludeTax = await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                            selectedOption.ProviderKey,
                            providerRatesIncludeTaxCache,
                            cancellationToken);
                        var quote = new QuotedShippingCost(
                            Math.Max(0m, selectedOption.Cost),
                            DateTime.UtcNow,
                            selectedOption.SelectionKey,
                            basketFingerprint,
                            ratesIncludeTax).KeepLowerPriceOf(session.QuotedShippingCosts.GetValueOrDefault(group.GroupId));
                        quotedShippingCosts[group.GroupId] = quote;
                        combinedShippingTotal += quote.Cost;

                        if (!ratesIncludeTax)
                        {
                            taxableShippingTotal += quote.Cost;
                        }
                    }
                }

                var draftLockedShippingInit = QuotedBasket.GetShippingAmount(updatedBasket);
                if (draftLockedShippingInit.HasValue)
                {
                    combinedShippingTotal = draftLockedShippingInit.Value;
                    await CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = updatedBasket,
                        CountryCode = destination.CountryCode,
                        RegionCode = destination.StateCode,
                        ShippingAmountOverride = draftLockedShippingInit.Value
                    }, cancellationToken);
                }
                else if (groupingResult.Groups.Count > 0)
                {
                    // Recalculate totals with the selected shipping amount
                    await CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = updatedBasket,
                        CountryCode = destination.CountryCode,
                        RegionCode = destination.StateCode,
                        ShippingAmountOverride = combinedShippingTotal,
                        TaxableShippingAmountOverride = taxableShippingTotal,
                        ShippingCharges = [.. quotedShippingCosts.Values.Select(quote => new ShippingCharge(quote.Cost, quote.RatesIncludeTax))]
                    }, cancellationToken);
                }
                else
                {
                    // No physical shipping groups (e.g. digital-only or unshippable destination) — ensure shipping is cleared
                    await CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = updatedBasket,
                        CountryCode = destination.CountryCode,
                        RegionCode = destination.StateCode,
                        ShippingAmountOverride = 0m,
                        TaxableShippingAmountOverride = 0m
                    }, cancellationToken);
                }

                // One address for both, so the billing address gets the new destination too. The session keeps a copy of that
                // one, and would forget the delivery choice as soon as the page saves the same address.
                if (usesDeliveryAddressForBilling)
                {
                    BillingAddressBox.UseDeliveryAddress(updatedBasket);
                }

                // Save addresses and shipping selections to session BEFORE refreshing promotional discounts
                // so BuildDiscountContextAsync sees the updated destination and selected shipping options.
                // The order takes its address from the session and its prices from the basket, so once the session has the
                // new country, an aborted request no longer stops the save of the basket.
                var keepsEmailOfAgent = AgentBasket.KeepsEmail(updatedBasket, parameters.IsEmailOfMember);
                await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
                {
                    BasketId = updatedBasket.Id,
                    Billing = keepsEmailOfAgent ? WithEmail(updatedBasket.BillingAddress, parameters.Email) : updatedBasket.BillingAddress,
                    Shipping = keepsEmailOfAgent ? WithEmail(updatedBasket.ShippingAddress, parameters.Email) : updatedBasket.ShippingAddress,
                    SameAsBilling = usesDeliveryAddressForBilling,
                    PreserveExistingMarketingPreference = true,
                    HasExplicitMarketingPreference = false,
                    PreservePickupShippingAddress = isPickup,
                    DetailsEmail = detailsBeforeInit is { } detailsBefore
                        ? DetailsOwner.FindEmail(session, detailsBefore, DetailsOwner.Read(updatedBasket, isPickup))
                        : null
                }, cancellationToken);

                if (groupingResult.Groups.Count > 0)
                {
                    // Save selections and quoted costs to session AFTER addresses so country/region/postal changes do not clear them
                    await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
                    {
                        BasketId = updatedBasket.Id,
                        Selections = finalSelections,
                        QuotedCosts = quotedShippingCosts
                    }, CancellationToken.None);
                }

                // Refresh promotional discounts (automatic + code) after initialization recalculation (skip for draft-locked baskets).
                if (checkoutDiscountService != null && !isDraftLockedInit)
                {
                    var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        updatedBasket,
                        destination.CountryCode,
                        CancellationToken.None);
                    updatedBasket = refreshResult.ResultObject ?? updatedBasket;
                    result.Messages.AddRange(refreshResult.Messages
                        .Where(m => m.ResultMessageType != ResultMessageType.Error));
                }

                // CalculateBasketAsync (called directly and inside RefreshPromotionalDiscountsAsync)
                // strips prior IsShippingError entries, so re-attach grouping errors afterward so the UI always displays them.
                foreach (var error in groupingResult.Errors)
                {
                    if (updatedBasket.Errors.Any(e => string.Equals(e.Message, error, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var isStockError = groupingResult.StockErrors.Contains(error);
                    updatedBasket.Errors.Add(new BasketError
                    {
                        Message = error,
                        IsShippingError = !isStockError,
                        IsStockError = isStockError
                    });
                }

                // ── Phase 3 (scope): Save calculated basket back to DB ──
                if (!parameters.IsPreview)
                {
                    await UpdateLoadedBasketAsync(updatedBasket, CancellationToken.None);

                    if (httpContextAccessor.HttpContext != null) httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;

                    if (abandonedCheckoutService != null && !keepsEmailOfAgent && !string.IsNullOrWhiteSpace(parameters.Email))
                    {
                        await abandonedCheckoutService.TrackCheckoutActivityAsync(updatedBasket, parameters.Email, cancellationToken);
                    }
                }

                result.ResultObject = new InitializeCheckoutResult
                {
                    Basket = updatedBasket,
                    GroupingResult = groupingResult,
                    AutoSelectedShippingOptions = finalSelections,
                    CombinedShippingTotal = combinedShippingTotal,
                    ShippingAutoSelected = shippingAutoSelected
                };

                return result;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} was modified concurrently during InitializeCheckoutAsync (attempt {Attempt}). Retrying.",
                        basketId, attempt + 1);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} concurrency conflict persisted after {MaxRetries} attempts in InitializeCheckoutAsync.",
                    basketId, maxRetries);
                throw;
            }
            catch (DbUpdateException ex) when (IsTransientSqliteLockException(ex))
            {
                if (attempt < maxRetries - 1)
                {
                    var delay = GetSqliteLockRetryDelay(attempt);
                    logger.LogWarning(ex,
                        "Basket {BasketId} hit SQLite lock during InitializeCheckoutAsync (attempt {Attempt}). Retrying in {DelayMs}ms.",
                        basketId, attempt + 1, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                logger.LogError(ex,
                    "Basket {BasketId} SQLite lock persisted after {MaxRetries} attempts in InitializeCheckoutAsync.",
                    basketId, maxRetries);
                throw;
            }
        }

        return result;
    }

    private static InitializeCheckoutParameters CreateDestinationOf(Address address, InitializeCheckoutParameters parameters) => new()
    {
        Basket = parameters.Basket,
        CountryCode = address.CountryCode!,
        StateCode = address.CountyState?.RegionCode,
        Email = parameters.Email,
        IsEmailOfMember = parameters.IsEmailOfMember
    };

    /// <inheritdoc />
    public async Task<CrudResult<InitializeCheckoutResult>> SetFulfillmentModeAsync(
        SetFulfillmentModeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<InitializeCheckoutResult>();
        var requestBasket = parameters.Basket;
        if (requestBasket == null || requestBasket.Id == Guid.Empty)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Basket not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var normalizedMode = string.Equals(parameters.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase)
            ? "pickup"
            : "ship";

        var basketId = requestBasket.Id;
        var session = parameters.Session;
        const int maxRetries = 3;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                result.Messages.Clear();
                Basket? updatedBasket = null;

                // ── Phase 1 (read scope): Load latest basket snapshot ──
                {
                    using var loadScope = efCoreScopeProvider.CreateScope();
                    updatedBasket = await loadScope.ExecuteWithContextAsync(async db =>
                        await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
                    loadScope.Complete();
                }

                if (updatedBasket == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Basket not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                if (QuotedBasket.IsQuote(updatedBasket))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "This checkout session is locked to a quoted draft order. Fulfillment mode cannot be changed.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return result;
                }

                // ── Phase 2 (no scope): Resolve pickup or ship grouping, effective shipping address, and totals ──
                var workingSession = CheckoutSessionService.CloneCheckoutSession(session);
                workingSession.FulfillmentMode = normalizedMode;
                workingSession.SelectedPickupWarehouseId = normalizedMode == "pickup" ? parameters.PickupWarehouseId : null;
                workingSession.SelectedShippingOptions = [];
                workingSession.SelectedDeliveryDates = [];
                workingSession.QuotedShippingCosts = [];

                Address? nextShippingAddress = null;
                Guid? resolvedPickupWarehouseId = null;
                var previousShippingCountry = updatedBasket.ShippingAddress.CountryCode;
                var wasPickupMode = string.Equals(session.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase);

                if (normalizedMode == "ship")
                {
                    (nextShippingAddress, workingSession.ShippingSameAsBilling) = BasketPickup.GetDelivery(session, updatedBasket);
                    if (string.IsNullOrWhiteSpace(nextShippingAddress.CountryCode))
                    {
                        // Nothing of the shopper's to restore: keep the basket's country, else the store's default.
                        nextShippingAddress.CountryCode = !string.IsNullOrWhiteSpace(updatedBasket.ShippingAddress.CountryCode)
                            ? updatedBasket.ShippingAddress.CountryCode
                            : (await GetEffectiveSettingsAsync(cancellationToken)).DefaultShippingCountry is { Length: > 0 } defaultShippingCountry
                                ? defaultShippingCountry
                                : Constants.FallbackCountryCode;
                        nextShippingAddress.Email ??= workingSession.BillingAddress.Email ?? updatedBasket.BillingAddress.Email;
                    }

                    workingSession.ShippingAddress = nextShippingAddress;
                    updatedBasket.ShippingAddress = BuildClonedAddress(nextShippingAddress);
                }
                else
                {
                    // Entering/updating pickup mode: never carry stale courier delivery instructions onto pickup orders
                    workingSession.DeliveryInstructions = null;
                }

                var groupingResult = await GetOrderGroupsAsync(
                    new GetOrderGroupsParameters
                    {
                        Basket = updatedBasket,
                        Session = workingSession
                    },
                    cancellationToken);

                Dictionary<Guid, string> finalSelections = [];
                var quotedShippingCosts = new Dictionary<Guid, QuotedShippingCost>();
                var combinedShippingTotal = 0m;
                var taxableShippingTotal = 0m;

                if (normalizedMode == "pickup")
                {
                    if (groupingResult.Groups.Count == 0)
                    {
                        if (groupingResult.Errors.Count > 0)
                        {
                            foreach (var error in groupingResult.Errors)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = error,
                                    ResultMessageType = ResultMessageType.Error
                                });
                            }
                        }
                        else
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = "Local pickup is not available for this order.",
                                ResultMessageType = ResultMessageType.Error
                            });
                        }

                        return result;
                    }

                    var pickupGroup = groupingResult.Groups[0];
                    resolvedPickupWarehouseId = pickupGroup.WarehouseId;

                    if (resolvedPickupWarehouseId.HasValue)
                    {
                        var pickupWarehouse = await warehouseService.GetWarehouseByIdAsync(
                            resolvedPickupWarehouseId.Value,
                            cancellationToken);
                        if (pickupWarehouse == null || !pickupWarehouse.AllowLocalPickup)
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = "Selected pickup location is not available for local pickup.",
                                ResultMessageType = ResultMessageType.Error
                            });
                            return result;
                        }

                        nextShippingAddress = BuildPickupShippingAddress(
                            pickupWarehouse.Address,
                            !string.IsNullOrWhiteSpace(workingSession.BillingAddress.Email) ||
                            !string.IsNullOrWhiteSpace(workingSession.BillingAddress.Name)
                                ? workingSession.BillingAddress
                                : updatedBasket.BillingAddress);
                        workingSession.ShippingAddress = nextShippingAddress;
                        updatedBasket.ShippingAddress = BuildClonedAddress(nextShippingAddress);
                    }

                    updatedBasket.DeliveryInstructions = null;
                    workingSession.ShippingSameAsBilling = false;
                    if (!string.IsNullOrEmpty(pickupGroup.SelectedShippingOptionId))
                    {
                        finalSelections[pickupGroup.GroupId] = pickupGroup.SelectedShippingOptionId;
                        var basketFingerprint = QuotedShippingCost.ComputeBasketFingerprint(
                            updatedBasket,
                            updatedBasket.ShippingAddress);
                        quotedShippingCosts[pickupGroup.GroupId] = new QuotedShippingCost(
                            0m,
                            DateTime.UtcNow,
                            pickupGroup.SelectedShippingOptionId,
                            basketFingerprint,
                            false);
                    }
                }
                else
                {
                    if (!groupingResult.Success && groupingResult.Groups.Count == 0)
                    {
                        foreach (var error in groupingResult.Errors)
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = error,
                                ResultMessageType = ResultMessageType.Error
                            });
                        }
                    }

                    if (groupingResult.Groups.Count > 0)
                    {
                        var strategy = ParseAutoSelectStrategy(_settings.ShippingAutoSelectStrategy);
                        finalSelections = ShippingAutoSelector.SelectOptions(groupingResult.Groups, strategy);
                        ShippingAutoSelector.ApplySelectionsToGroups(groupingResult.Groups, finalSelections);
                        var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                        var basketFingerprint = QuotedShippingCost.ComputeBasketFingerprint(updatedBasket, updatedBasket.ShippingAddress);
                        foreach (var group in groupingResult.Groups)
                        {
                            if (!finalSelections.TryGetValue(group.GroupId, out var selKey))
                            {
                                continue;
                            }

                            var selectedOption = group.AvailableShippingOptions
                                .FirstOrDefault(o => o.SelectionKey == selKey);
                            if (selectedOption == null)
                            {
                                continue;
                            }

                            var ratesIncludeTax = await basketCalculationService.DoesShippingProviderIncludeTaxAsync(
                                selectedOption.ProviderKey,
                                providerRatesIncludeTaxCache,
                                cancellationToken);
                            var quote = new QuotedShippingCost(
                                Math.Max(0m, selectedOption.Cost),
                                DateTime.UtcNow,
                                selectedOption.SelectionKey,
                                basketFingerprint,
                                ratesIncludeTax).KeepLowerPriceOf(session.QuotedShippingCosts.GetValueOrDefault(group.GroupId));
                            quotedShippingCosts[group.GroupId] = quote;
                            combinedShippingTotal += quote.Cost;
                            if (!ratesIncludeTax)
                            {
                                taxableShippingTotal += quote.Cost;
                            }
                        }
                    }
                }

                // Recalculate totals using effective shipping address (pickup warehouse jurisdiction in pickup mode)
                var effectiveCountryCode = updatedBasket.ShippingAddress.CountryCode;
                var effectiveRegionCode = updatedBasket.ShippingAddress.CountyState?.RegionCode;
                var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
                var countryChanged = !effectiveSettings.IsSameCountry(previousShippingCountry, effectiveCountryCode);
                var isDraftLocked = QuotedBasket.IsQuote(updatedBasket);

                if (countryChanged && !isDraftLocked)
                {
                    BasketPricingContextHelper.ClearMarket(updatedBasket, effectiveSettings.PricesIncludeTax);
                    await RefreshBasketLineItemPricesAsync(
                        updatedBasket,
                        cancellationToken,
                        forceCountryResolution: true,
                        repriceFrozenLines: true);
                }

                if (normalizedMode == "ship" || resolvedPickupWarehouseId.HasValue)
                {
                    BasketPickup.SetLocation(updatedBasket, resolvedPickupWarehouseId);
                }

                await CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = updatedBasket,
                    CountryCode = effectiveCountryCode,
                    RegionCode = effectiveRegionCode,
                    ShippingAmountOverride = combinedShippingTotal,
                    TaxableShippingAmountOverride = taxableShippingTotal,
                    ShippingCharges = [.. quotedShippingCosts.Values.Select(quote => new ShippingCharge(quote.Cost, quote.RatesIncludeTax))],
                    OriginWarehouseIdOverride = normalizedMode == "pickup" ? resolvedPickupWarehouseId : null
                }, cancellationToken);

                await checkoutSessionService.SaveFulfillmentModeAsync(
                    updatedBasket.Id,
                    normalizedMode,
                    resolvedPickupWarehouseId ?? (normalizedMode == "pickup" ? parameters.PickupWarehouseId : null),
                    nextShippingAddress,
                    cancellationToken);

                if (finalSelections.Count > 0)
                {
                    await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
                    {
                        BasketId = updatedBasket.Id,
                        Selections = finalSelections,
                        DeliveryDates = [],
                        QuotedCosts = quotedShippingCosts
                    }, cancellationToken);
                }

                if (checkoutDiscountService != null && !isDraftLocked)
                {
                    var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                        updatedBasket,
                        effectiveCountryCode,
                        combinedShippingTotal,
                        taxableShippingTotal,
                        cancellationToken);
                    updatedBasket = refreshResult.ResultObject ?? updatedBasket;
                    result.Messages.AddRange(refreshResult.Messages
                        .Where(m => m.ResultMessageType != ResultMessageType.Error));
                }

                foreach (var error in groupingResult.Errors)
                {
                    if (updatedBasket.Errors.Any(e => string.Equals(e.Message, error, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var isStockError = groupingResult.StockErrors.Contains(error);
                    updatedBasket.Errors.Add(new BasketError
                    {
                        Message = error,
                        IsShippingError = !isStockError,
                        IsStockError = isStockError
                    });
                }

                updatedBasket.DateUpdated = DateTime.UtcNow;

                // ── Phase 3 (write scope): Persist basket ──
                if (!parameters.IsPreview)
                {
                    using var saveScope = efCoreScopeProvider.CreateScope();
                    await saveScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        db.Baskets.Update(updatedBasket);
                        updatedBasket.ConcurrencyStamp = Guid.NewGuid().ToString();
                        await db.SaveChangesAsync(cancellationToken);
                        return true;
                    });
                    saveScope.Complete();
                }

                if (!parameters.IsPreview && httpContextAccessor.HttpContext != null)
                {
                    httpContextAccessor.HttpContext.Items[BasketCacheKey] = updatedBasket;
                }

                if (normalizedMode == "pickup")
                {
                    if (!wasPickupMode)
                    {
                        session.StashedShippingAddress = BuildClonedAddress(session.ShippingAddress);
                        session.StashedShippingSameAsBilling = session.ShippingSameAsBilling;
                    }

                    session.DeliveryInstructions = null;
                }
                else if (wasPickupMode)
                {
                    session.StashedShippingAddress = null;
                    session.StashedShippingSameAsBilling = null;
                }

                session.FulfillmentMode = normalizedMode;
                session.SelectedPickupWarehouseId = resolvedPickupWarehouseId ?? (normalizedMode == "pickup" ? parameters.PickupWarehouseId : null);
                session.ShippingSameAsBilling = workingSession.ShippingSameAsBilling;
                if (nextShippingAddress != null)
                {
                    session.ShippingAddress = BuildClonedAddress(nextShippingAddress);
                }
                session.SelectedShippingOptions = finalSelections;
                session.SelectedDeliveryDates = [];
                session.QuotedShippingCosts = quotedShippingCosts;

                result.ResultObject = new InitializeCheckoutResult
                {
                    Basket = updatedBasket,
                    GroupingResult = groupingResult,
                    AutoSelectedShippingOptions = finalSelections,
                    CombinedShippingTotal = combinedShippingTotal,
                    ShippingAutoSelected = finalSelections.Count > 0
                };

                return result;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning(ex,
                        "Basket {BasketId} was modified concurrently during SetFulfillmentModeAsync (attempt {Attempt}). Retrying.",
                        basketId, attempt + 1);
                    continue;
                }

                throw;
            }
            catch (DbUpdateException ex) when (IsTransientSqliteLockException(ex))
            {
                if (attempt < maxRetries - 1)
                {
                    var delay = GetSqliteLockRetryDelay(attempt);
                    logger.LogWarning(ex,
                        "Basket {BasketId} hit SQLite lock during SetFulfillmentModeAsync (attempt {Attempt}). Retrying in {DelayMs}ms.",
                        basketId, attempt + 1, delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                throw;
            }
        }

        return result;
    }

    private static Address BuildPickupShippingAddress(Address? warehouseAddress, Address? customerContact)
    {
        var address = BuildClonedAddress(warehouseAddress);
        if (!string.IsNullOrWhiteSpace(customerContact?.Name))
        {
            address.Name = customerContact.Name;
        }
        if (!string.IsNullOrWhiteSpace(customerContact?.Email))
        {
            address.Email = customerContact.Email;
        }
        if (!string.IsNullOrWhiteSpace(customerContact?.Phone))
        {
            address.Phone = customerContact.Phone;
        }
        return address;
    }

    private static Address BuildClonedAddress(Address? source) => source == null
        ? new Address()
        : new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = new CountyState
            {
                Name = source.CountyState?.Name,
                RegionCode = source.CountyState?.RegionCode
            },
            PostalCode = source.PostalCode,
            Country = source.Country,
            CountryCode = source.CountryCode,
            Email = source.Email,
            Phone = source.Phone
        };

    /// <summary>
    /// Compares two addresses for equality.
    /// Used to detect if addresses have actually changed to avoid unnecessary basket timestamp updates.
    /// </summary>
    private static bool AddressesEqual(Address? a, Address? b)
    {
        if (a == null && b == null)
        {
            return true;
        }

        if (a == null || b == null)
        {
            return false;
        }

        return string.Equals(a.Name, b.Name, StringComparison.Ordinal) &&
               string.Equals(a.Company, b.Company, StringComparison.Ordinal) &&
               string.Equals(a.AddressOne, b.AddressOne, StringComparison.Ordinal) &&
               string.Equals(a.AddressTwo, b.AddressTwo, StringComparison.Ordinal) &&
               string.Equals(a.TownCity, b.TownCity, StringComparison.Ordinal) &&
               string.Equals(a.CountyState.RegionCode, b.CountyState.RegionCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.PostalCode, b.PostalCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.CountryCode, b.CountryCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(a.Phone, b.Phone, StringComparison.Ordinal) &&
               string.Equals(a.Email, b.Email, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTransientSqliteLockException(DbUpdateException ex)
    {
        if (ex.InnerException is not SqliteException sqliteEx)
        {
            return false;
        }

        return sqliteEx.SqliteErrorCode is 5 or 6 ||
               sqliteEx.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
               sqliteEx.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan GetSqliteLockRetryDelay(int attempt)
    {
        var baseDelayMs = 100 * (1 << Math.Clamp(attempt, 0, 5));
        var jitterMs = Random.Shared.Next(25, 100);
        return TimeSpan.FromMilliseconds(baseDelayMs + jitterMs);
    }

    /// <summary>
    /// Compares two shipping selection dictionaries for equality.
    /// Used to detect if shipping selections have actually changed to avoid unnecessary basket timestamp updates.
    /// </summary>
    private static bool ShippingSelectionsEqual(
        IReadOnlyDictionary<Guid, string>? existing,
        IReadOnlyDictionary<Guid, string>? newSelections)
    {
        if (existing == null && newSelections == null)
        {
            return true;
        }

        if (existing == null || newSelections == null)
        {
            return false;
        }

        if (existing.Count != newSelections.Count)
        {
            return false;
        }

        foreach (var kvp in existing)
        {
            if (!newSelections.TryGetValue(kvp.Key, out var newValue) || newValue != kvp.Value)
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> BasketHasDigitalProductsAsync(
        BasketHasDigitalProductsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var productIds = basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0) return false;

        // LineItem.ProductId stores the variant Product.Id (not ProductRoot.Id)
        var variants = await productService.GetVariantsByIds(productIds, cancellationToken);
        var digitalByProductId = new Dictionary<Guid, bool>();

        if (variants is { Count: > 0 })
        {
            foreach (var variant in variants)
            {
                digitalByProductId[variant.Id] = variant.ProductRoot?.IsDigitalProduct == true;
            }
        }

        // Fallback for any caller that passes ProductRoot.Id directly in a test fixture
        var unresolvedIds = productIds.Where(id => !digitalByProductId.ContainsKey(id)).ToList();
        if (unresolvedIds.Count > 0)
        {
            var roots = await productService.GetProductRootsByIds(unresolvedIds, cancellationToken);
            if (roots is { Count: > 0 })
            {
                foreach (var root in roots)
                {
                    digitalByProductId[root.Id] = root.IsDigitalProduct;
                }
            }
        }

        if (digitalByProductId.Count == 0) return false;

        var hasDigital = false;
        foreach (var lineItem in basket.LineItems.Where(li => li.ProductId.HasValue))
        {
            if (!digitalByProductId.TryGetValue(lineItem.ProductId!.Value, out var isDigital)) continue;

            lineItem.ExtendedData["IsDigital"] = isDigital;
            lineItem.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct] = !isDigital;

            if (isDigital)
            {
                hasDigital = true;
            }
        }

        // A bundle with a digital part is sent like any product, and gives a download as well
        var bundleIds = variants?.Where(v => v.IsBundle).Select(v => v.Id).ToHashSet() ?? [];
        var bundleLines = basket.LineItems
            .Where(li => li.ProductId is { } id && bundleIds.Contains(id) || li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DigitalPartIds))
            .ToList();
        if (await BundleDigitalParts.MarkAsync(efCoreScopeProvider, bundleLines, cancellationToken))
        {
            hasDigital = true;
        }

        return hasDigital;
    }

    /// <inheritdoc />
    public Task<CheckoutSessionState?> GetSessionStateAsync(
        GetSessionStateParameters parameters,
        CancellationToken cancellationToken = default)
        => checkoutProtocolStateService.GetSessionStateAsync(parameters, cancellationToken);

    private static ShippingAutoSelectStrategy ParseAutoSelectStrategy(string? value) => value switch
    {
        "fastest" => ShippingAutoSelectStrategy.Fastest,
        "cheapest-then-fastest" => ShippingAutoSelectStrategy.CheapestThenFastest,
        _ => ShippingAutoSelectStrategy.Cheapest
    };

    private static string? BuildAddonSelectionSignature(IReadOnlyList<Merchello.Core.Shared.Dtos.AddonSelectionDto> addons)
    {
        if (addons.Count == 0)
        {
            return null;
        }

        return string.Join("|", addons
            .OrderBy(x => x.OptionId)
            .ThenBy(x => x.ValueId)
            .Select(x => $"{x.OptionId:N}:{x.ValueId:N}"));
    }

    private static (List<Merchello.Core.Shared.Dtos.AddonSelectionDto> NormalizedSelections, string? ErrorMessage) ValidateAddonSelections(
        IReadOnlyCollection<Merchello.Core.Products.Models.ProductOption> addonOptions,
        IReadOnlyList<Merchello.Core.Shared.Dtos.AddonSelectionDto> selectedAddons)
    {
        var normalizedSelections = selectedAddons
            .GroupBy(a => new { a.OptionId, a.ValueId })
            .Select(g => g.First())
            .ToList();

        if (normalizedSelections.Count == 0)
        {
            var missingRequiredWithoutSelections = addonOptions
                .Where(o => o.IsRequired)
                .Select(o => string.IsNullOrWhiteSpace(o.Name) ? "Required add-on" : o.Name!.Trim())
                .ToList();

            if (missingRequiredWithoutSelections.Count > 0)
            {
                return ([], $"Please select required add-on(s): {string.Join(", ", missingRequiredWithoutSelections)}.");
            }

            return ([], null);
        }

        if (addonOptions.Count == 0)
        {
            return ([], "This product does not support add-ons.");
        }

        var optionLookup = addonOptions.ToDictionary(o => o.Id);
        var selectedByOption = normalizedSelections
            .GroupBy(s => s.OptionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var missingRequiredOptions = addonOptions
            .Where(o => o.IsRequired && !selectedByOption.ContainsKey(o.Id))
            .Select(o => string.IsNullOrWhiteSpace(o.Name) ? "Required add-on" : o.Name!.Trim())
            .ToList();

        if (missingRequiredOptions.Count > 0)
        {
            return ([], $"Please select required add-on(s): {string.Join(", ", missingRequiredOptions)}.");
        }

        foreach (var (optionId, selectionsForOption) in selectedByOption)
        {
            if (!optionLookup.TryGetValue(optionId, out var option))
            {
                return ([], "One or more selected add-ons are invalid for this product.");
            }

            if (!option.IsMultiSelect && selectionsForOption.Count > 1)
            {
                var optionName = string.IsNullOrWhiteSpace(option.Name) ? "This add-on option" : option.Name;
                return ([], $"{optionName} only allows one selection.");
            }

            var validValueIds = option.ProductOptionValues
                .Select(v => v.Id)
                .ToHashSet();

            if (selectionsForOption.Any(selection => !validValueIds.Contains(selection.ValueId)))
            {
                var optionName = string.IsNullOrWhiteSpace(option.Name) ? "An add-on option" : option.Name;
                return ([], $"One or more selected values are invalid for {optionName}.");
            }
        }

        return (normalizedSelections, null);
    }

    private async Task<(bool IsBlocked, LineItem? ParentLine)> IsRequiredAddonRemovalBlockedAsync(
        Basket basket,
        LineItem addonLineItem,
        CancellationToken ct)
    {
        var parentId = addonLineItem.GetParentLineItemId();
        var parentLine = parentId.HasValue
            ? basket.LineItems.FirstOrDefault(li => li.Id == parentId.Value)
            : (!string.IsNullOrWhiteSpace(addonLineItem.DependantLineItemSku)
                ? basket.LineItems.FirstOrDefault(li =>
                    li.LineItemType == LineItemType.Product &&
                    string.Equals(li.Sku, addonLineItem.DependantLineItemSku, StringComparison.Ordinal))
                : null);

        if (parentLine?.ProductId is not Guid parentProductId || parentProductId == Guid.Empty)
        {
            return (false, parentLine);
        }

        var parentProduct = await productService.GetProduct(new Products.Services.Parameters.GetProductParameters
        {
            ProductId = parentProductId,
            IncludeProductRoot = true,
            NoTracking = true
        }, ct);

        var requiredAddonOptionIds = parentProduct?.ProductRoot?.ProductOptions
            .Where(o => !o.IsVariant && o.IsRequired)
            .Select(o => o.Id)
            .ToHashSet();

        if (requiredAddonOptionIds is not { Count: > 0 })
        {
            return (false, parentLine);
        }

        Guid? addonOptionId = null;
        if (addonLineItem.ExtendedData.TryGetValue("AddonOptionId", out var rawOptId) &&
            Guid.TryParse(rawOptId.UnwrapJsonElement()?.ToString(), out var parsedOptId))
        {
            addonOptionId = parsedOptId;
        }

        // Fail closed if add-on lacks option metadata while parent has required options.
        if (!addonOptionId.HasValue)
        {
            return (true, parentLine);
        }

        if (!requiredAddonOptionIds.Contains(addonOptionId.Value))
        {
            return (false, parentLine);
        }

        // Block if removing this add-on leaves zero remaining selections for the required option on the parent line.
        var hasRemainingSelectionForOption = basket.LineItems.Any(li =>
            li.Id != addonLineItem.Id &&
            li.LineItemType == LineItemType.Addon &&
            li.IsAddonLinkedToParent(parentLine) &&
            li.ExtendedData.TryGetValue("AddonOptionId", out var siblingOptObj) &&
            Guid.TryParse(siblingOptObj.UnwrapJsonElement()?.ToString(), out var siblingOptId) &&
            siblingOptId == addonOptionId.Value);

        return (!hasRemainingSelectionForOption, parentLine);
    }

    private static void RebuildParentAddonSelectionSignature(Basket basket, LineItem parentLine)
    {
        var remainingAddons = new List<Merchello.Core.Shared.Dtos.AddonSelectionDto>();
        foreach (var li in basket.LineItems.Where(li => li.LineItemType == LineItemType.Addon && li.IsAddonLinkedToParent(parentLine)))
        {
            if (li.ExtendedData.TryGetValue("AddonOptionId", out var optObj) &&
                li.ExtendedData.TryGetValue("AddonValueId", out var valObj) &&
                Guid.TryParse(optObj.UnwrapJsonElement()?.ToString(), out var optId) &&
                Guid.TryParse(valObj.UnwrapJsonElement()?.ToString(), out var valId))
            {
                remainingAddons.Add(new Merchello.Core.Shared.Dtos.AddonSelectionDto
                {
                    OptionId = optId,
                    ValueId = valId
                });
            }
        }

        var updatedSig = BuildAddonSelectionSignature(remainingAddons);
        if (string.IsNullOrEmpty(updatedSig))
        {
            parentLine.ExtendedData.Remove(Constants.ExtendedDataKeys.AddonSelectionSignature);
        }
        else
        {
            parentLine.ExtendedData[Constants.ExtendedDataKeys.AddonSelectionSignature] = updatedSig;
        }
    }

    private async Task<bool> IsProductAllowedInActiveStoreAsync(Guid productRootId, CancellationToken ct)
    {
        if (storeContext == null ||
            storeContext.IsAllStoresScope ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return true;
        }

        if (multiStoreService == null)
        {
            return false;
        }

        var allowed = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
        return allowed == null || allowed.Contains(productRootId);
    }

    private async Task<(IReadOnlyList<Guid>? CustomerSegmentIds, IReadOnlyList<Guid>? MemberGroupKeys, IReadOnlyList<string>? MemberGroupNames)> ResolvePricingAudienceAsync(
        Guid? customerId,
        CancellationToken ct)
    {
        IReadOnlyList<Guid>? segmentIds = null;
        if (customerId.HasValue && customerSegmentService != null)
        {
            var ids = await customerSegmentService.GetCustomerSegmentIdsAsync(customerId.Value, ct);
            if (ids is { Count: > 0 })
            {
                segmentIds = ids;
            }
        }

        IReadOnlyList<Guid>? memberGroupKeys = null;
        IReadOnlyList<string>? memberGroupNames = null;
        if (checkoutMemberService != null)
        {
            var (keys, names) = await checkoutMemberService.GetCurrentMemberGroupsAsync(ct);
            if (keys is { Count: > 0 }) memberGroupKeys = keys;
            if (names is { Count: > 0 }) memberGroupNames = names;
        }

        return (segmentIds, memberGroupKeys, memberGroupNames);
    }

    private async Task<ResolvedProductPrice?> ApplyResolvedUnitPriceAsync(
        Basket basket,
        LineItem lineItem,
        Products.Models.Product? product,
        string? countryCode,
        CancellationToken ct,
        bool isRefresh = false,
        bool forceCountryResolution = false,
        bool deferBasketContextUpdate = false)
    {
        if (!lineItem.ProductId.HasValue || lineItem.ProductId.Value == Guid.Empty)
        {
            return null;
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(ct);
        var storeCurrency = effectiveSettings.StoreCurrencyCode;
        var targetCurrency = string.IsNullOrWhiteSpace(basket.Currency) ? storeCurrency : basket.Currency;

        var effectiveSale = product?.GetEffectiveSalePricing();

        var homeTaxCountryCode = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
            ? effectiveSettings.HomeTaxCountryCode
            : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

        if (priceResolutionService == null && productPricingResolver == null)
        {
            if (effectiveSale.HasValue)
            {
                lineItem.Amount = effectiveSale.Value.EffectivePrice;
            }

            await ApplySellingPlanPricingToLineItemAsync(
                lineItem,
                storeCurrency,
                targetCurrency,
                presentmentToStoreRate: null,
                storePricesIncludeTax: effectiveSettings.PricesIncludeTax,
                targetPricesIncludeTax: basket.PricesIncludeTax,
                homeTaxCountryCode: homeTaxCountryCode,
                destinationCountryCode: countryCode ?? basket.ShippingAddress?.CountryCode,
                destinationRegionCode: basket.ShippingAddress?.CountyState?.RegionCode,
                ct);
            return null;
        }

        var resolvedCountry = !string.IsNullOrWhiteSpace(countryCode)
            ? countryCode
            : (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : effectiveSettings.DefaultShippingCountry);
        var resolved = await ResolveLinePriceAsync(
            basket,
            lineItem,
            product,
            Math.Max(1, lineItem.Quantity),
            resolvedCountry,
            forceCountryResolution,
            ct);

        BasketPricingContextHelper.KeepTaxBasisOfPricedLines(basket, effectiveSettings.PricesIncludeTax);
        if (!deferBasketContextUpdate)
        {
            BasketPricingContextHelper.ApplyDeterministicBasketContext(
                basket,
                [resolved],
                effectiveSettings.PricesIncludeTax,
                allowExplicitCountryReset: !string.IsNullOrWhiteSpace(resolvedCountry) && (forceCountryResolution || isRefresh));
        }

        var pricesIncludeTax = resolved.PricesIncludeTax;
        decimal? resolvedPresentmentToStoreRate = null;
        if (resolved.IsFixedPresentmentOverride &&
            string.Equals(resolved.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            {
                lineItem.PresentmentUnitPriceOverride = resolved.UnitPrice;
                lineItem.PriceListId = resolved.PriceListId;
                lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                lineItem.Amount = resolved.UnitPrice;
                resolvedPresentmentToStoreRate = 1m;
            }
            else
            {
                var presentmentToStore = await exchangeRateCache.GetRateAsync(targetCurrency, storeCurrency, ct);
                if (presentmentToStore is > 0m)
                {
                    lineItem.PresentmentUnitPriceOverride = resolved.UnitPrice;
                    lineItem.PriceListId = resolved.PriceListId;
                    lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                    lineItem.Amount = currencyService.Round(resolved.UnitPrice * presentmentToStore.Value, storeCurrency);
                    resolvedPresentmentToStoreRate = presentmentToStore.Value;
                }
                else
                {
                    // FX unavailable: clear foreign override fields rather than pairing with unconverted store-currency Amount (S03-03).
                    lineItem.PresentmentUnitPriceOverride = null;
                    lineItem.PriceListId = null;
                    lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                    if (resolved.PriceListId.HasValue)
                    {
                        // The line keeps its catalogue price, not the price list's.
                        pricesIncludeTax = effectiveSettings.PricesIncludeTax;
                    }
                }
            }
        }
        else
        {
            if (isRefresh || !lineItem.PresentmentUnitPriceOverride.HasValue)
            {
                lineItem.PresentmentUnitPriceOverride = null;
                lineItem.PriceListId = null;
                lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
            }
            else
            {
                // The line keeps the fixed price it came with.
                pricesIncludeTax = lineItem.GetPricesIncludeTax(pricesIncludeTax);
                if (!lineItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency) &&
                    !string.IsNullOrWhiteSpace(targetCurrency))
                {
                    lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                }
            }

            if (string.Equals(resolved.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(resolved.Source, "LiveExchangeRate", StringComparison.OrdinalIgnoreCase))
            {
                lineItem.Amount = resolved.UnitPrice;
            }
            else if (effectiveSale.HasValue)
            {
                // Ensure store-currency base Amount always reflects effective scheduled sale price even under live FX.
                lineItem.Amount = effectiveSale.Value.EffectivePrice;
            }
        }

        lineItem.SetPricesIncludeTax(pricesIncludeTax);
        lineItem.RecordPriceFromQuantity(resolved, effectiveSettings.FreezeBasketPrices);
        if (isRefresh)
        {
            // Add-on prices come from the catalogue, so they follow the market or store again.
            foreach (var addon in basket.LineItems.Where(li => li.IsAddonLinkedToParent(lineItem)))
            {
                addon.ExtendedData.Remove(Constants.ExtendedDataKeys.LinePricesIncludeTax);
            }
        }

        await ApplySellingPlanPricingToLineItemAsync(
            lineItem,
            storeCurrency,
            targetCurrency,
            resolvedPresentmentToStoreRate,
            storePricesIncludeTax: effectiveSettings.PricesIncludeTax,
            targetPricesIncludeTax: pricesIncludeTax,
            homeTaxCountryCode: homeTaxCountryCode,
            destinationCountryCode: resolvedCountry,
            destinationRegionCode: basket.ShippingAddress?.CountyState?.RegionCode,
            ct);

        return resolved;
    }

    private async Task ApplySellingPlanPricingToLineItemAsync(
        LineItem lineItem,
        string storeCurrency,
        string targetCurrency,
        decimal? presentmentToStoreRate,
        bool storePricesIncludeTax,
        bool targetPricesIncludeTax,
        string? homeTaxCountryCode,
        string? destinationCountryCode,
        string? destinationRegionCode,
        CancellationToken ct)
    {
        if (!lineItem.IsSubscriptionLine())
        {
            return;
        }

        var (discountType, discountValue) = lineItem.GetSellingPlanDiscount();
        var isZeroUpfront = lineItem.IsZeroUpfrontTrialLine();
        var hasSellingPlan = lineItem.GetSellingPlanId().HasValue;
        if (!hasSellingPlan && !isZeroUpfront && discountType == SellingPlanDiscountType.None)
        {
            return;
        }

        decimal destinationTaxRate = 0m;
        decimal homeTaxRate = 0m;
        if (storePricesIncludeTax != targetPricesIncludeTax &&
            discountType is SellingPlanDiscountType.FixedAmount or SellingPlanDiscountType.FixedPrice)
        {
            var taxGroupId = lineItem.TaxGroupId is { } tgId && tgId != Guid.Empty ? (Guid?)tgId : null;
            if (!storePricesIncludeTax && targetPricesIncludeTax)
            {
                destinationTaxRate = taxService != null && taxGroupId.HasValue && !string.IsNullOrWhiteSpace(destinationCountryCode)
                    ? await taxService.GetApplicableRateAsync(taxGroupId.Value, destinationCountryCode, destinationRegionCode, ct)
                    : lineItem.TaxRate;
            }
            else if (storePricesIncludeTax && !targetPricesIncludeTax)
            {
                homeTaxRate = taxService != null && taxGroupId.HasValue && !string.IsNullOrWhiteSpace(homeTaxCountryCode)
                    ? await taxService.GetApplicableRateAsync(taxGroupId.Value, homeTaxCountryCode, null, ct)
                    : lineItem.TaxRate;
            }
        }

        var storeTaxAdjustedRate = SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
            baseExchangeRateFromStore: 1m,
            storePricesIncludeTax,
            targetPricesIncludeTax,
            destinationTaxRate,
            homeTaxRate);

        var trialDays = lineItem.GetSubscriptionTrialDays();
        var baseStoreUnitPrice = lineItem.Amount;
        var (upfrontStore, recurringStore, _) = SellingPlanPricingHelper.ComputePrices(
            baseStoreUnitPrice,
            discountType,
            discountValue,
            trialDays,
            isZeroUpfront,
            storeCurrency,
            currencyService,
            exchangeRateFromStore: storeTaxAdjustedRate);

        if (upfrontStore < baseStoreUnitPrice)
        {
            lineItem.OriginalAmount = baseStoreUnitPrice;
        }

        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount] = recurringStore;
        lineItem.Amount = upfrontStore;

        if (lineItem.PresentmentUnitPriceOverride.HasValue)
        {
            var storeToPresentment = 1m;
            var fxUnavailable = false;
            if (!string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            {
                var rate = presentmentToStoreRate ?? await exchangeRateCache.GetRateAsync(targetCurrency, storeCurrency, ct);
                if (rate is > 0m)
                {
                    storeToPresentment = 1m / rate.Value;
                }
                else if (discountType is SellingPlanDiscountType.FixedAmount or SellingPlanDiscountType.FixedPrice)
                {
                    fxUnavailable = true;
                }
            }

            if (fxUnavailable)
            {
                // FX unavailable for store-currency FixedAmount/FixedPrice selling plan: clear foreign override
                // rather than applying an unconverted 1:1 rate (matching S03-03).
                lineItem.PresentmentUnitPriceOverride = null;
                lineItem.PriceListId = null;
                lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
            }
            else
            {
                var presentmentTaxAdjustedRate = SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
                    baseExchangeRateFromStore: storeToPresentment,
                    storePricesIncludeTax,
                    targetPricesIncludeTax,
                    destinationTaxRate,
                    homeTaxRate);

                var (upfrontPresentment, recurringPresentment, _) = SellingPlanPricingHelper.ComputePrices(
                    lineItem.PresentmentUnitPriceOverride.Value,
                    discountType,
                    discountValue,
                    trialDays,
                    isZeroUpfront,
                    targetCurrency,
                    currencyService,
                    exchangeRateFromStore: presentmentTaxAdjustedRate);

                lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount] = recurringPresentment;
                lineItem.PresentmentUnitPriceOverride = upfrontPresentment;
            }
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
        }
    }

    private Task<ResolvedProductPrice> ResolveUnitPriceCoreAsync(
        Guid productId,
        string? sku,
        decimal baseStorePrice,
        decimal? compareAtStorePrice,
        string storeCurrency,
        string targetCurrency,
        int quantity,
        string? resolvedCountry,
        Guid? effectiveMarketId,
        IReadOnlyList<Guid>? segmentIds,
        IReadOnlyList<Guid>? memberGroupKeys,
        IReadOnlyList<string>? memberGroupNames,
        bool storePricesIncludeTax,
        Dictionary<string, string> customProps,
        CancellationToken ct)
    {
        if (productPricingResolver != null)
        {
            return productPricingResolver.ResolveUnitPriceAsync(new ProductPricingResolutionContext
            {
                ProductId = productId,
                Sku = sku,
                BasePriceInStoreCurrency = baseStorePrice,
                CompareAtPriceInStoreCurrency = compareAtStorePrice,
                StoreCurrencyCode = storeCurrency,
                TargetCurrencyCode = targetCurrency,
                Quantity = quantity,
                CountryCode = resolvedCountry,
                MarketId = effectiveMarketId,
                CustomerSegmentIds = segmentIds,
                MemberGroupKeys = memberGroupKeys,
                MemberGroupNames = memberGroupNames,
                StorePricesIncludeTax = storePricesIncludeTax,
                CustomProperties = customProps.Count > 0 ? customProps : null
            }, ct);
        }

        return priceResolutionService!.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = baseStorePrice,
            CompareAtPriceInStoreCurrency = compareAtStorePrice,
            StoreCurrencyCode = storeCurrency,
            TargetCurrencyCode = targetCurrency,
            Quantity = quantity,
            CountryCode = resolvedCountry,
            MarketId = effectiveMarketId,
            CustomerSegmentIds = segmentIds,
            MemberGroupKeys = memberGroupKeys,
            MemberGroupNames = memberGroupNames,
            StorePricesIncludeTax = storePricesIncludeTax
        }, ct);
    }

    /// <summary>
    /// Payment forms that load inside the checkout page (hosted fields, widgets) create the invoice as soon as
    /// the form mounts and reuse it when the shopper presses Pay. Purely cosmetic/contact corrections (name, street,
    /// phone, or a separate same-country/region billing address on a physical order) are mirrored onto this basket's
    /// unpaid invoice. Any tax-, shipping-, region-, pickup-location-, or email-significant change MUST NOT mutate
    /// the invoice in place: instead it clears <c>session.InvoiceId</c> and cancels the unpaid payment-free invoice
    /// so checkout creates a freshly priced invoice with recalculated tax, shipping, and serviceability.
    /// An invoice whose payment is still in flight is left exactly as the shopper paid it.
    /// </summary>
    private async Task SyncUnpaidCheckoutInvoiceAddressesAsync(Basket basket, CancellationToken cancellationToken)
    {
        var basketId = basket.Id;
        try
        {
            var session = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);
            if (session.InvoiceId is not { } invoiceId || invoiceId == Guid.Empty)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            if (invoice == null ||
                invoice.BasketId != basketId ||
                invoice.IsCancelled ||
                invoice.IsDeleted ||
                !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
                invoice.Payments?.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment) == true ||
                UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(invoice, DateTime.UtcNow))
            {
                return;
            }

            static bool SameIgnoreCase(string? a, string? b) =>
                string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var requiresShipping = await BasketRequiresPhysicalShippingAsync(basket, cancellationToken);

            var shippingJurisdictionChanged =
                !SameIgnoreCase(invoice.ShippingAddress?.CountryCode, session.ShippingAddress?.CountryCode) ||
                !SameIgnoreCase(invoice.ShippingAddress?.CountyState?.RegionCode, session.ShippingAddress?.CountyState?.RegionCode) ||
                !SameIgnoreCase(invoice.ShippingAddress?.PostalCode, session.ShippingAddress?.PostalCode);

            var billingIdentityOrJurisdictionChanged =
                !SameIgnoreCase(invoice.BillingAddress?.Email, session.BillingAddress?.Email) ||
                !SameIgnoreCase(invoice.BillingAddress?.CountryCode, session.BillingAddress?.CountryCode) ||
                !SameIgnoreCase(invoice.BillingAddress?.CountyState?.RegionCode, session.BillingAddress?.CountyState?.RegionCode) ||
                (!requiresShipping && !SameIgnoreCase(invoice.BillingAddress?.PostalCode, session.BillingAddress?.PostalCode));

            var hasLocalPickupOrder = invoice.Orders?.Any(o => o.FulfillmentType == Shipping.Models.ShipmentType.LocalPickup) == true;
            var localPickupLocationChanged = hasLocalPickupOrder &&
                (!SameIgnoreCase(invoice.ShippingAddress?.AddressOne, session.ShippingAddress?.AddressOne) ||
                 !SameIgnoreCase(invoice.ShippingAddress?.AddressTwo, session.ShippingAddress?.AddressTwo) ||
                 !SameIgnoreCase(invoice.ShippingAddress?.TownCity, session.ShippingAddress?.TownCity) ||
                 !SameIgnoreCase(invoice.ShippingAddress?.CountyState?.RegionCode, session.ShippingAddress?.CountyState?.RegionCode) ||
                 !SameIgnoreCase(invoice.ShippingAddress?.PostalCode, session.ShippingAddress?.PostalCode) ||
                 !SameIgnoreCase(invoice.ShippingAddress?.CountryCode, session.ShippingAddress?.CountryCode));

            if (shippingJurisdictionChanged || billingIdentityOrJurisdictionChanged || localPickupLocationChanged)
            {
                logger.LogInformation(
                    "Invalidating unpaid checkout invoice {InvoiceId} for basket {BasketId} after pricing/jurisdiction/email address change.",
                    invoiceId,
                    basketId);

                if (invoiceService is ICheckoutInvoiceService checkoutInvoiceService)
                {
                    var cancelResult = await checkoutInvoiceService.CancelUnpaidInvoiceAsync(
                        invoiceId,
                        LatePaymentHandler.CheckoutDetailsChangedReason,
                        cancellationToken);
                    cancelResult.LogErrorMessages(logger);
                    if (!cancelResult.ResultObject)
                    {
                        return;
                    }
                }
                else
                {
                    (await invoiceService.CancelInvoiceAsync(
                        new Accounting.Services.Parameters.CancelInvoiceParameters
                        {
                            InvoiceId = invoiceId,
                            Reason = LatePaymentHandler.CheckoutDetailsChangedReason
                        },
                        cancellationToken)).LogErrorMessages(logger);
                }

                await checkoutSessionService.ClearInvoiceIdAsync(basketId, cancellationToken);
                return;
            }

            if (session.BillingAddress != null && !CheckoutAddressesMatch(invoice.BillingAddress, session.BillingAddress))
            {
                (await invoiceService.UpdateBillingAddressAsync(invoiceId, session.BillingAddress, cancellationToken))
                    .LogErrorMessages(logger);
            }

            if (session.ShippingAddress != null &&
                InvoiceDeliveryAddress.For(invoice, session.ShippingAddress) is var deliveryAddress &&
                !CheckoutAddressesMatch(invoice.ShippingAddress, deliveryAddress))
            {
                (await invoiceService.UpdateShippingAddressAsync(invoiceId, deliveryAddress, cancellationToken))
                    .LogErrorMessages(logger);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The addresses themselves are saved; a failed mirror must not block the shopper from paying.
            logger.LogError(ex, "Failed to sync checkout addresses to the unpaid invoice for basket {BasketId}", basketId);
        }
    }

    private async Task<bool> BasketRequiresPhysicalShippingAsync(Basket basket, CancellationToken cancellationToken)
    {
        var sellableItems = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
            .ToList();
        if (sellableItems.Count == 0)
        {
            return false;
        }

        // Populate IsDigital/IsPhysicalProduct flags if product items exist
        _ = await BasketHasDigitalProductsAsync(
            new BasketHasDigitalProductsParameters { Basket = basket },
            cancellationToken);

        return sellableItems.Any(li =>
            !li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsPhysicalProduct, out var isPhys) ||
            isPhys.UnwrapJsonElement() is not false);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Basket>> SaveOrderNotesAsync(
        SaveOrderNotesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Basket>();
        var basket = parameters.Basket;

        // Enforce runtime Store Settings toggles so disabled fields cannot be persisted via direct API calls
        var runtimeCheckout = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Checkout
            : null;
        var allowOrderNotes = runtimeCheckout?.ShowOrderNotes ?? true;
        var allowDeliveryInstructions = runtimeCheckout?.ShowDeliveryInstructions ?? true;
        var allowGiftOptions = runtimeCheckout?.ShowGiftOptions ?? true;

        var customerNote = allowOrderNotes && !string.IsNullOrWhiteSpace(parameters.CustomerNote)
            ? parameters.CustomerNote.Trim()
            : null;
        var deliveryInstructions = allowDeliveryInstructions && !string.IsNullOrWhiteSpace(parameters.DeliveryInstructions)
            ? parameters.DeliveryInstructions.Trim()
            : null;
        var isGift = allowGiftOptions && parameters.IsGift;
        var giftMessage = isGift && !string.IsNullOrWhiteSpace(parameters.GiftMessage)
            ? parameters.GiftMessage.Trim()
            : null;

        if (customerNote is { Length: > 2000 })
        {
            result.AddErrorMessage("Order note must be 2,000 characters or fewer.");
            return result;
        }

        if (deliveryInstructions is { Length: > 1000 })
        {
            result.AddErrorMessage("Delivery instructions must be 1,000 characters or fewer.");
            return result;
        }

        if (giftMessage is { Length: > 1000 })
        {
            result.AddErrorMessage("Gift message must be 1,000 characters or fewer.");
            return result;
        }

        var basketId = basket.Id;
        Basket? updatedBasket = null;
        const int maxRetries = 3;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                using var scope = efCoreScopeProvider.CreateScope();
                updatedBasket = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var tracked = await db.Baskets.FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken);
                    if (tracked == null)
                    {
                        return null;
                    }

                    tracked.CustomerNote = customerNote;
                    tracked.DeliveryInstructions = deliveryInstructions;
                    tracked.IsGift = isGift;
                    tracked.GiftMessage = giftMessage;
                    tracked.DateUpdated = DateTime.UtcNow;
                    tracked.ConcurrencyStamp = Guid.NewGuid().ToString();
                    await db.SaveChangesAsync(cancellationToken);
                    return tracked;
                }, cancellationToken);
                scope.Complete();
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxRetries - 1)
            {
                continue;
            }
        }

        if (updatedBasket == null)
        {
            result.AddErrorMessage("Basket not found.");
            return result;
        }

        basket.CustomerNote = customerNote;
        basket.DeliveryInstructions = deliveryInstructions;
        basket.IsGift = isGift;
        basket.GiftMessage = giftMessage;
        basket.ConcurrencyStamp = updatedBasket.ConcurrencyStamp;
        basket.DateUpdated = updatedBasket.DateUpdated;

        await checkoutSessionService.SaveOrderNotesAsync(
            basketId,
            customerNote,
            deliveryInstructions,
            isGift,
            giftMessage,
            cancellationToken);

        await SyncUnpaidCheckoutInvoiceNotesAsync(
            basketId,
            customerNote,
            deliveryInstructions,
            isGift,
            giftMessage,
            cancellationToken);

        result.ResultObject = basket;
        return result;
    }

    private async Task SyncUnpaidCheckoutInvoiceNotesAsync(
        Guid basketId,
        string? customerNote,
        string? deliveryInstructions,
        bool isGift,
        string? giftMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = await checkoutSessionService.GetSessionAsync(basketId, cancellationToken);
            if (session.InvoiceId is not { } invoiceId || invoiceId == Guid.Empty)
            {
                return;
            }

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var invoice = await db.Invoices
                    .Include(i => i.Payments)
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                if (invoice == null ||
                    invoice.BasketId != basketId ||
                    invoice.IsCancelled ||
                    invoice.Payments?.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment) == true)
                {
                    return false;
                }

                invoice.CustomerNote = customerNote;
                invoice.DeliveryInstructions = deliveryInstructions;
                invoice.IsGift = isGift;
                invoice.GiftMessage = giftMessage;
                invoice.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }, cancellationToken);
            scope.Complete();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to sync checkout order notes to the unpaid invoice for basket {BasketId}", basketId);
        }
    }

    internal static bool CheckoutAddressesMatch(Address? left, Address? right)
    {
        if (left == null || right == null)
        {
            return left == null && right == null;
        }

        static bool Same(string? a, string? b) =>
            string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.Ordinal);

        return Same(left.Name, right.Name) &&
               Same(left.Company, right.Company) &&
               Same(left.AddressOne, right.AddressOne) &&
               Same(left.AddressTwo, right.AddressTwo) &&
               Same(left.TownCity, right.TownCity) &&
               Same(left.CountyState?.Name, right.CountyState?.Name) &&
               Same(left.CountyState?.RegionCode, right.CountyState?.RegionCode) &&
               Same(left.PostalCode, right.PostalCode) &&
               Same(left.Country, right.Country) &&
               Same(left.CountryCode, right.CountryCode) &&
               Same(left.Email, right.Email) &&
               Same(left.Phone, right.Phone);
    }

    /// <inheritdoc />
    public async Task<Basket> CloneRecoveredBasketForGuestAsync(
        Basket sourceBasket,
        CancellationToken cancellationToken = default)
    {
        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var effectiveCurrency = !string.IsNullOrWhiteSpace(sourceBasket.Currency)
            ? sourceBasket.Currency
            : effectiveSettings.StoreCurrencyCode;
        var effectiveSymbol = !string.IsNullOrWhiteSpace(sourceBasket.CurrencySymbol)
            ? sourceBasket.CurrencySymbol
            : effectiveSettings.CurrencySymbol;
        var guestBasket = basketFactory.Create(null, effectiveCurrency, effectiveSymbol);
        guestBasket.StoreId = sourceBasket.StoreId;
        guestBasket.Culture = sourceBasket.Culture;
        guestBasket.MarketId = sourceBasket.MarketId;
        guestBasket.PricesIncludeTax = sourceBasket.PricesIncludeTax;

        guestBasket.BillingAddress = CreateDestinationOnly(sourceBasket.BillingAddress);
        guestBasket.ShippingAddress = CreateDestinationOnly(sourceBasket.ShippingAddress);
        guestBasket.LineItems = CopyLineItems(sourceBasket);

        if (QuotedBasket.IsQuote(sourceBasket))
        {
            // The copy of a quote is that quote too. It ends with its draft order, and nothing can be changed in it.
            QuotedBasket.CopyQuote(sourceBasket, guestBasket);
        }
        else
        {
            // Of the basket's private data only this: what the shopper took out is not added again
            var declined = DeclinedAutoAdds.Load(guestBasket, DeclinedAutoAdds.Read(sourceBasket));
            declined.Save(guestBasket);
            RecoveredItems.MarkAsCopyOf(guestBasket, sourceBasket.Id);

            var memberPriceListIds = await GetMemberPriceListIdsAsync(guestBasket, cancellationToken);
            var memberPrices = guestBasket.LineItems
                .Where(li => IsFrozenProduct(li) && li.PriceListId is { } id && memberPriceListIds.Contains(id))
                .ToDictionary(li => li.Id, _ => PricedForAnotherMarket);
            await RepriceMergedFrozenLinesAsync(guestBasket, memberPrices, guestBasket.ShippingAddress.CountryCode, cancellationToken);
        }

        await SaveBasketAsync(new SaveBasketParameters { Basket = guestBasket }, cancellationToken);
        return guestBasket;
    }

    /// <inheritdoc />
    public async Task<OpenRecoveredBasketResult> OpenRecoveredBasketAsync(
        OpenRecoveredBasketParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var recovered = parameters.Basket;
        httpContextAccessor.HttpContext?.Items.Remove(BasketCacheKey);
        var visitorBasket = await GetBasket(new GetBasketParameters(), cancellationToken);
        if (visitorBasket?.Id == recovered.Id)
        {
            // An earlier press of the button may have set their own basket aside.
            visitorBasket = await FindSetAsideBasketAsync(recovered, cancellationToken);
        }

        if (AgentBasket.IsAgentBasket(visitorBasket) || QuotedBasket.IsQuote(visitorBasket))
        {
            // Nothing goes into the checkout of an agent or a quote. The visitor's own cart is the one that waits behind it.
            visitorBasket = await FindOwnCartAsync(recovered, cancellationToken);
        }

        // Once the session of the agent has ended, nobody pays for that basket. The visitor gets an ordinary copy of it.
        var isOfAgent = AgentBasket.IsAgentBasket(recovered);
        var isAgentCheckout = isOfAgent && await IsAgentCheckoutOpenAsync(recovered.Id, cancellationToken);
        var isOwnBasket = parameters.IsOwnBasket && isOfAgent == isAgentCheckout;
        if (isAgentCheckout && httpContextAccessor.HttpContext is { } currentRequest)
        {
            AgentBasket.RememberOwnCart(visitorBasket, currentRequest, _settings.Cookies, storeContext);
        }

        if (visitorBasket == null ||
            isAgentCheckout ||
            QuotedBasket.IsQuote(recovered) || // RefreshRecoveredBasketAsync remembers the visitor's cart
            !visitorBasket.LineItems.Any(li => li.LineItemType is LineItemType.Product or LineItemType.Custom))
        {
            visitorBasket = null;
        }

        if (!isOwnBasket &&
            visitorBasket != null &&
            RecoveredItems.GetSourceBasketIds(visitorBasket).Contains(recovered.Id) &&
            await IsAnyBeingPaidAsync([visitorBasket.Id], cancellationToken))
        {
            // They are paying for the copy they got from this link before. Another copy would only be ordered twice.
            return new OpenRecoveredBasketResult { Basket = visitorBasket, IsVisitorsBasket = true };
        }

        // A basket that is being paid is deleted with everything in it once the payment settles. So nothing goes into it,
        // and nothing that may be paid already goes out of it.
        var isSetAside = visitorBasket != null &&
            await IsAnyBeingPaidAsync(isOwnBasket ? [visitorBasket.Id, recovered.Id] : [visitorBasket.Id], cancellationToken);
        var isVisitorsBasket = false;
        if (isOwnBasket)
        {
            // The basket of a signed-in visitor is safe: their next request merges the recovered one into it.
            if (visitorBasket != null && !isSetAside && visitorBasket.CustomerId == recovered.CustomerId)
            {
                recovered = await MergeStoredBasketsAsync(recovered.Id, visitorBasket.Id, cancellationToken) ?? recovered;
            }

            if (!QuotedBasket.IsQuote(recovered) && !isAgentCheckout)
            {
                RecoveredItems.MarkAsFromLink(recovered);
            }
        }
        else if (visitorBasket == null || isSetAside)
        {
            recovered = await CloneRecoveredBasketForGuestAsync(recovered, cancellationToken);
        }
        else
        {
            recovered = await AddCopyToStoredBasketAsync(visitorBasket.Id, recovered, cancellationToken) ?? visitorBasket;
            isVisitorsBasket = true;
        }

        if (isSetAside && visitorBasket!.CustomerId == null)
        {
            var httpContext = httpContextAccessor.HttpContext;
            SetAsideBasketCookie.Write(
                httpContext,
                _settings.Cookies,
                storeContext,
                [recovered.Id, visitorBasket.Id, .. SetAsideBasketCookie.Read(httpContext, storeContext)]);
        }

        if (httpContextAccessor.HttpContext != null)
        {
            httpContextAccessor.HttpContext.Items[BasketCacheKey] = recovered;
        }

        return new OpenRecoveredBasketResult
        {
            Basket = recovered,
            IsVisitorsBasket = isVisitorsBasket,
            HasSetAsideBasket = isSetAside
        };
    }

    private async Task<bool> IsAgentCheckoutOpenAsync(Guid basketId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var session = await scope.ExecuteWithContextAsync(async db => await db.ProtocolSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == basketId, cancellationToken));
        scope.Complete();
        return session != null && AgentBasket.IsOpen(session);
    }

    private async Task<bool> IsAnyBeingPaidAsync(IReadOnlyCollection<Guid> basketIds, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isBeingPaid = await scope.ExecuteWithContextAsync(db => BasketPayments.IsAnyBeingPaidAsync(db, basketIds, cancellationToken));
        scope.Complete();
        return isBeingPaid;
    }

    /// <summary>
    /// The basket that the visitor had before the recovered one, when the two could not be merged.
    /// </summary>
    private async Task<Basket?> FindSetAsideBasketAsync(Basket recovered, CancellationToken cancellationToken)
    {
        var setAsideIds = SetAsideBasketCookie.Read(httpContextAccessor.HttpContext, storeContext);
        if (recovered.CustomerId == null && setAsideIds.Count == 0)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var basket = await scope.ExecuteWithContextAsync(async db =>
        {
            var baskets = db.Baskets
                .AsNoTracking()
                .ApplyStoreScope(storeContext, b => b.StoreId)
                .Where(AgentBasket.IsOwnBasket)
                .Where(QuotedBasket.IsOrdinary)
                .Where(b => b.Id != recovered.Id);
            return await (recovered.CustomerId is { } customerId
                    ? baskets.Where(b => b.CustomerId == customerId)
                    : baskets.Where(b => b.CustomerId == null && setAsideIds.Contains(b.Id)))
                .OrderByDescending(b => b.DateUpdated)
                .FirstOrDefaultAsync(cancellationToken);
        });
        scope.Complete();
        return basket;
    }

    /// <summary>
    /// The guest's own cart, while the checkout of an agent or a quote has its place in the basket cookie.
    /// </summary>
    private async Task<Basket?> FindOwnCartAsync(Basket recovered, CancellationToken cancellationToken)
    {
        var cookieName = StorefrontCookieHelper.ResolveCookieName(QuotedBasket.OwnCartCookie, storeContext);
        if (!Guid.TryParse(httpContextAccessor.HttpContext?.Request.Cookies[cookieName], out var ownCartId) || ownCartId == recovered.Id)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var basket = await scope.ExecuteWithContextAsync(async db => await db.Baskets
            .AsNoTracking()
            .ApplyStoreScope(storeContext, b => b.StoreId)
            .Where(AgentBasket.IsOwnBasket)
            .Where(QuotedBasket.IsOrdinary)
            .FirstOrDefaultAsync(b => b.Id == ownCartId && b.CustomerId == null, cancellationToken));
        scope.Complete();
        return basket;
    }

    /// <summary>
    /// The basket a guest goes on with: the one in their cookie, or when that is gone or emptied (N-246),
    /// one that was set aside with items.
    /// </summary>
    private async Task<Guid?> ReturnToSetAsideBasketAsync(
        Guid? cookieBasketId,
        List<Guid> setAsideIds,
        CancellationToken cancellationToken)
    {
        List<Guid> candidates = cookieBasketId is { } id ? [id, .. setAsideIds] : setAsideIds;
        Dictionary<Guid, bool> existingHasItems;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var loaded = await scope.ExecuteWithContextAsync(async db => await db.Baskets
                .AsNoTracking()
                .ApplyStoreScope(storeContext, b => b.StoreId)
                .Where(b => candidates.Contains(b.Id))
                .Select(b => new { b.Id, b.LineItems })
                .ToListAsync(cancellationToken));
            existingHasItems = loaded.ToDictionary(b => b.Id, b => b.LineItems.Count > 0);
            scope.Complete();
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (existingHasItems.Count == 0)
        {
            SetAsideBasketCookie.Delete(httpContext, _settings.Cookies, storeContext);
            return cookieBasketId;
        }

        // Prefer the first candidate that still has items; fall back to the first existing candidate if all are empty.
        var basketId = candidates.FirstOrDefault(id => existingHasItems.TryGetValue(id, out var hasItems) && hasItems);
        if (basketId == Guid.Empty)
        {
            basketId = candidates.First(existingHasItems.ContainsKey);
        }

        // Update the basket cookie when there was no cookie OR when the cookie pointed to a basket that still exists
        // as empty (N-246). Never overwrite a cookie that points to a deleted/ordered basket: the payment return page
        // recognises the shopper by that ID.
        var shouldUpdateCookie = cookieBasketId == null ||
            (basketId != cookieBasketId.Value && existingHasItems.TryGetValue(cookieBasketId.Value, out var cookieHasItems) && !cookieHasItems);
        if (shouldUpdateCookie && httpContext != null && !httpContext.Response.HasStarted)
        {
            httpContext.Response.Cookies.Append(
                StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext),
                basketId.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    _settings.Cookies,
                    httpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(30),
                    httpOnly: true));
        }

        return basketId;
    }

    /// <summary>
    /// Two baskets are not merged while one of them is being paid, because that one is deleted when its payment settles.
    /// The member goes on with one of them, and gets the other back when that one is gone.
    /// </summary>
    /// <returns>The basket to go on with, or null when the two can be merged.</returns>
    private async Task<Basket?> KeepApartAsync(Basket memberBasket, Basket cookieBasket, CancellationToken cancellationToken)
    {
        if (RecoveredItems.HoldsOnlyCopiesOf(cookieBasket, memberBasket.Id) ||
            !await IsAnyBeingPaidAsync([memberBasket.Id, cookieBasket.Id], cancellationToken))
        {
            return null;
        }

        if (RecoveredItems.IsFromLink(cookieBasket))
        {
            return cookieBasket;
        }

        // Both can belong to the member already: then an earlier request kept them apart.
        if (cookieBasket.CustomerId == memberBasket.CustomerId)
        {
            return memberBasket;
        }

        // Somebody who signs in after a declined payment goes on with what they were paying. While the money is on its way
        // they go on with the other one, and keep that one whatever happens to the payment.
        return memberBasket.LineItems.Any(li => li.LineItemType is LineItemType.Product or LineItemType.Custom) &&
               await HasPaymentInFlightAsync(cookieBasket.Id, cancellationToken) &&
               !await HasPaymentInFlightAsync(memberBasket.Id, cancellationToken)
            ? memberBasket
            : cookieBasket;
    }

    /// <summary>
    /// Gives the customer the basket whose payment is on its way, behind the one they go on with. A customer's newest basket
    /// is the one in front, also after that payment fails. The two are merged when its order is cancelled.
    /// </summary>
    private async Task SetAsideForCustomerAsync(Basket paidBasket, Basket basketInUse, Guid customerId, CancellationToken cancellationToken)
    {
        basketInUse.DateUpdated = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var stored = await db.Baskets.FirstOrDefaultAsync(b => b.Id == paidBasket.Id && b.CustomerId == null, cancellationToken);
            if (stored != null)
            {
                stored.CustomerId = customerId;
                CopyShopperDetails(paidBasket, stored);
                await db.SaveChangesAsync(cancellationToken);
            }

            return await db.Baskets
                .Where(b => b.Id == basketInUse.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.DateUpdated, basketInUse.DateUpdated), cancellationToken);
        });
        scope.Complete();
    }

    /// <inheritdoc />
    public async Task<bool> RemoveDetailsOfSomeoneElseAsync(
        RemoveDetailsOfSomeoneElseParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var lookup = new GetBasketByIdParameters { BasketId = parameters.BasketId };
        var basket = await GetBasketByIdAsync(lookup, cancellationToken);
        if (basket is not { CustomerId: null } ||
            AgentBasket.IsAgentBasket(basket) ||
            !await RemoveDetailsOfSomeoneElseAsync(basket, _ => Task.FromResult<string?>(parameters.Email), cancellationToken))
        {
            return false;
        }

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await UpdateLoadedBasketAsync(basket, cancellationToken);
                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                // Another request of the same page changed the basket. The session no longer has the details.
                var current = await GetBasketByIdAsync(lookup, cancellationToken);
                if (current == null)
                {
                    return true;
                }

                CopyShopperDetails(basket, current);
                basket = current;
            }
        }

        if (httpContextAccessor.HttpContext?.Items[BasketCacheKey] is Basket cached && cached.Id == basket.Id)
        {
            httpContextAccessor.HttpContext.Items[BasketCacheKey] = basket;
        }

        return true;
    }

    private Task<bool> RemoveDetailsOfSomeoneElseAsync(Basket guestBasket, Guid customerId, CancellationToken cancellationToken) =>
        RemoveDetailsOfSomeoneElseAsync(guestBasket, async ct =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var email = await scope.ExecuteWithContextAsync(async db => await db.Customers
                .Where(c => c.Id == customerId)
                .Select(c => c.Email)
                .FirstOrDefaultAsync(ct));
            scope.Complete();
            return email;
        }, cancellationToken);

    /// <summary>
    /// Somebody else can have used this browser as a guest. The customer who signs in gets their items, but what they typed
    /// only when the email address is the customer's own. A guest who typed nothing that tells who they are is the customer.
    /// </summary>
    /// <returns>Whether the details were taken out. They are out of the session then, and of the object, but not saved.</returns>
    private async Task<bool> RemoveDetailsOfSomeoneElseAsync(
        Basket guestBasket,
        Func<CancellationToken, Task<string?>> getOwnEmailAsync,
        CancellationToken cancellationToken)
    {
        if (QuotedBasket.IsQuote(guestBasket))
        {
            return false;
        }

        var session = httpContextAccessor.HttpContext is { Response.HasStarted: false }
            ? await BasketPickup.GetSessionAsync(checkoutSessionService, guestBasket, cancellationToken)
            : null;
        var isPickup = session == null ? BasketPickup.GetLocation(guestBasket) != null : BasketPickup.IsChosenIn(session);
        var delivery = isPickup ? session?.StashedShippingAddress : guestBasket.ShippingAddress;
        string?[] known = string.IsNullOrWhiteSpace(session?.DetailsEmail)
            ? [guestBasket.BillingAddress?.Email, guestBasket.ShippingAddress?.Email, session?.StashedShippingAddress?.Email]
            : [session.DetailsEmail];
        List<string> emails = known
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email!)
            .ToList();
        if (emails.Count == 0 && !BillingAddressBox.HasAddress(guestBasket.BillingAddress) && !BillingAddressBox.HasAddress(delivery))
        {
            return false;
        }

        var ownEmail = await getOwnEmailAsync(cancellationToken);
        if (emails.Count > 0 && emails.All(email => DetailsOwner.IsSameEmail(email, ownEmail)))
        {
            if (session != null && DetailsOwner.IsStashOfSomebodyElse(session, ownEmail))
            {
                await checkoutSessionService.SaveDetailsEmailAsync(
                    new SaveDetailsEmailParameters { BasketId = guestBasket.Id, Email = ownEmail!, IsSignIn = true }, cancellationToken);
            }

            return false;
        }

        if (session != null)
        {
            BasketPickup.UseChoiceOf(session, guestBasket);
        }

        var destination = CreateDestinationOnly(delivery);
        guestBasket.BillingAddress = CreateDestinationOnly(
            string.IsNullOrWhiteSpace(destination.CountryCode) ? guestBasket.BillingAddress : destination);
        guestBasket.ShippingAddress = isPickup ? WithoutContact(guestBasket.ShippingAddress) : destination;
        guestBasket.CustomerNote = null;
        guestBasket.DeliveryInstructions = null;
        guestBasket.IsGift = false;
        guestBasket.GiftMessage = null;
        if (session != null)
        {
            // Checkout shows what this browser has in its session
            await checkoutSessionService.RemoveShopperDetailsAsync(new RemoveShopperDetailsParameters
            {
                BasketId = guestBasket.Id,
                Billing = guestBasket.BillingAddress,
                Shipping = guestBasket.ShippingAddress,
                StashedShipping = destination,
                KeepGiftCards = await HasPaymentInFlightAsync(guestBasket.Id, cancellationToken)
            }, cancellationToken);
        }

        await EndAbandonedCheckoutOfSomeoneElseAsync(guestBasket.Id, ownEmail, cancellationToken);
        return true;
    }

    /// <summary>
    /// The address of a pickup location, without the shopper who was going to collect the order there.
    /// </summary>
    private static Locality.Models.Address WithoutContact(Locality.Models.Address? address)
    {
        var location = BillingAddressBox.Copy(address);
        location.Name = string.Empty;
        location.Email = null;
        location.Phone = null;
        return location;
    }

    private static void CopyShopperDetails(Basket from, Basket to)
    {
        to.BillingAddress = BillingAddressBox.Copy(from.BillingAddress);
        to.ShippingAddress = BillingAddressBox.Copy(from.ShippingAddress);
        to.CustomerNote = from.CustomerNote;
        to.DeliveryInstructions = from.DeliveryInstructions;
        to.IsGift = from.IsGift;
        to.GiftMessage = from.GiftMessage;
    }

    /// <summary>
    /// Gives the customer's basket what the shopper typed for the one in this browser, before that one is removed. What the
    /// customer's own basket has stays.
    /// </summary>
    /// <returns>Whether it got the addresses, and with them the way of delivery.</returns>
    private static bool TakeOverShopperDetails(Basket customerBasket, Basket guestBasket)
    {
        if (string.IsNullOrWhiteSpace(customerBasket.CustomerNote))
        {
            customerBasket.CustomerNote = guestBasket.CustomerNote;
        }

        if (!customerBasket.IsGift)
        {
            customerBasket.IsGift = guestBasket.IsGift;
            customerBasket.GiftMessage = guestBasket.GiftMessage;
        }

        var isDestinationOnly = !BillingAddressBox.HasAddress(guestBasket.BillingAddress) && !BillingAddressBox.HasAddress(guestBasket.ShippingAddress);
        if (BillingAddressBox.HasAddress(customerBasket.BillingAddress) ||
            BillingAddressBox.HasAddress(customerBasket.ShippingAddress) ||
            string.IsNullOrWhiteSpace(guestBasket.ShippingAddress.CountryCode) ||
            (isDestinationOnly && !string.IsNullOrWhiteSpace(customerBasket.ShippingAddress.CountryCode)))
        {
            return false;
        }

        var ownEmail = customerBasket.BillingAddress.Email;
        customerBasket.BillingAddress = BillingAddressBox.Copy(guestBasket.BillingAddress);
        customerBasket.ShippingAddress = BillingAddressBox.Copy(guestBasket.ShippingAddress);
        if (!string.IsNullOrWhiteSpace(ownEmail))
        {
            customerBasket.BillingAddress.Email = ownEmail;
        }

        customerBasket.DeliveryInstructions = guestBasket.DeliveryInstructions;
        BasketPickup.SetLocation(customerBasket, BasketPickup.GetLocation(guestBasket));
        return true;
    }

    /// <summary>
    /// The country and region of an address, which prices and tax need, without who lives there.
    /// </summary>
    private Locality.Models.Address CreateDestinationOnly(Locality.Models.Address? address)
    {
        var destination = addressFactory.CreateAddress(
            name: string.Empty,
            addressOne: string.Empty,
            addressTwo: null,
            townCity: string.Empty,
            postalCode: string.Empty,
            countryCode: address?.CountryCode ?? string.Empty,
            countyState: address?.CountyState?.Name,
            regionCode: address?.CountyState?.RegionCode,
            phone: null,
            email: null);
        destination.Country = address?.Country;
        return destination;
    }

    private async Task<bool> HasPaymentInFlightAsync(Guid basketId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isInFlight = await scope.ExecuteWithContextAsync(db => BasketPayments.HasPaymentInFlightAsync(db, basketId, cancellationToken));
        scope.Complete();
        return isInFlight;
    }

    /// <summary>
    /// Takes copies of a customer's basket out again when that basket was paid for.
    /// </summary>
    private async Task<bool> RemovePaidCopiesAsync(Basket basket, HashSet<Guid> sourceBasketIds, CancellationToken cancellationToken)
    {
        HashSet<Guid> orderedIds;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            orderedIds = await scope.ExecuteWithContextAsync(async db =>
            {
                var ordered = await BasketPayments.GetOrderedAsync(db, sourceBasketIds, cancellationToken);
                return ordered.Count > 0 && await BasketPayments.HasPaymentInFlightAsync(db, basket.Id, cancellationToken) ? [] : ordered;
            });
            scope.Complete();
        }

        if (orderedIds.Count == 0)
        {
            return false;
        }

        RecoveredItems.RemoveCopiesOf(basket, orderedIds);
        return true;
    }

    /// <summary>
    /// Moves everything in the visitor's basket to the recovered one, in one transaction.
    /// </summary>
    private async Task<Basket?> MergeStoredBasketsAsync(Guid recoveredBasketId, Guid visitorBasketId, CancellationToken cancellationToken)
    {
        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        Dictionary<Guid, int> frozenBeforeMerge = [];
        Basket? merged;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            merged = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var recovered = await db.Baskets.FirstOrDefaultAsync(b => b.Id == recoveredBasketId, cancellationToken);
                var visitorBasket = await db.Baskets.FirstOrDefaultAsync(b => b.Id == visitorBasketId, cancellationToken);
                if (recovered == null || visitorBasket == null)
                {
                    return recovered;
                }

                frozenBeforeMerge = RememberFrozenLines(recovered, visitorBasket, settings);
                MergeAnonymousBasketItems(recovered, visitorBasket, keepLarger: true);
                RecoveredItems.MarkAsFromLink(recovered);
                await MoveAbandonedCheckoutAsync(db, visitorBasket, recovered, cancellationToken);
                db.Baskets.Remove(visitorBasket);
                await db.SaveChangesAsync(cancellationToken);
                return recovered;
            }, cancellationToken);
            scope.Complete();
        }

        if (merged != null)
        {
            // Saved with the rest by RefreshRecoveredBasketAsync
            await RepriceMergedFrozenLinesAsync(merged, frozenBeforeMerge, merged.ShippingAddress?.CountryCode, cancellationToken);
        }

        return merged;
    }

    /// <summary>
    /// Puts a copy of the recovered items in the visitor's basket. The recovered basket itself, which belongs to a
    /// customer who is not signed in here, stays as it is.
    /// </summary>
    private async Task<Basket?> AddCopyToStoredBasketAsync(Guid visitorBasketId, Basket recovered, CancellationToken cancellationToken)
    {
        var copy = basketFactory.Create(null, recovered.Currency ?? string.Empty, recovered.CurrencySymbol ?? string.Empty);
        copy.MarketId = recovered.MarketId;
        copy.ShippingAddress.CountryCode = recovered.ShippingAddress?.CountryCode;
        copy.LineItems = CopyLineItems(recovered);
        var declined = DeclinedAutoAdds.Load(copy, DeclinedAutoAdds.Read(recovered));
        declined.Save(copy);
        RecoveredItems.MarkAsCopyOf(copy, recovered.Id);

        var settings = await GetEffectiveSettingsAsync(cancellationToken);
        var memberPriceListIds = await GetMemberPriceListIdsAsync(copy, cancellationToken);
        Dictionary<Guid, int> frozenBeforeMerge = [];
        Basket? visitorBasket;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            visitorBasket = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var stored = await db.Baskets.FirstOrDefaultAsync(b => b.Id == visitorBasketId, cancellationToken);
                if (stored != null)
                {
                    frozenBeforeMerge = RememberFrozenLines(stored, copy, settings, memberPriceListIds);
                    MergeAnonymousBasketItems(stored, copy, keepLarger: true);
                    RecoveredItems.MarkAsFromLink(stored);
                    await db.SaveChangesAsync(cancellationToken);
                }

                return stored;
            }, cancellationToken);
            scope.Complete();
        }

        if (visitorBasket != null)
        {
            // Saved with the rest by RefreshRecoveredBasketAsync
            await RepriceMergedFrozenLinesAsync(visitorBasket, frozenBeforeMerge, visitorBasket.ShippingAddress?.CountryCode, cancellationToken);
        }

        return visitorBasket;
    }

    /// <summary>
    /// Copies the lines under new ids, with the links between them.
    /// </summary>
    private List<LineItem> CopyLineItems(Basket sourceBasket)
    {
        var idMap = new Dictionary<Guid, Guid>();
        var clonedItems = new List<LineItem>(sourceBasket.LineItems.Count);
        foreach (var item in sourceBasket.LineItems)
        {
            var clone = lineItemFactory.CloneForBasketAdd(item, item.Quantity);
            AgentBasket.ForgetAgent(clone);
            idMap[item.Id] = clone.Id;
            clonedItems.Add(clone);
        }

        // Remap dependent line item links (add-ons, linked discounts) to their cloned parent IDs
        foreach (var clone in clonedItems)
        {
            if (clone.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ParentLineItemId, out var rawParent) &&
                Guid.TryParse(rawParent.UnwrapJsonElement()?.ToString(), out var oldParentId) &&
                idMap.TryGetValue(oldParentId, out var newParentId))
            {
                clone.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = newParentId.ToString();
            }
        }

        return clonedItems;
    }

    /// <inheritdoc />
    public async Task RefreshBasketMarketPricingAsync(
        Basket basket,
        string? countryCode,
        string? currencyCode,
        CancellationToken cancellationToken = default)
    {
        if (QuotedBasket.IsQuote(basket))
        {
            return;
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var normalizedCountry = string.IsNullOrWhiteSpace(countryCode) ? null : countryCode.Trim().ToUpperInvariant();
        var normalizedCurrency = string.IsNullOrWhiteSpace(currencyCode) ? null : currencyCode.Trim().ToUpperInvariant();
        var countryChanged = normalizedCountry != null && !effectiveSettings.IsSameCountry(basket.ShippingAddress?.CountryCode, normalizedCountry);
        var currencyChanged = normalizedCurrency != null && !effectiveSettings.IsSameCurrency(basket.Currency, normalizedCurrency);

        if (!string.IsNullOrWhiteSpace(normalizedCountry))
        {
            basket.ShippingAddress ??= addressFactory.CreateCountryOnly(normalizedCountry);
            basket.ShippingAddress.CountryCode = normalizedCountry;
        }

        if (!string.IsNullOrWhiteSpace(normalizedCurrency))
        {
            basket.Currency = normalizedCurrency;
        }

        var frozenProductItems = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && li.FrozenUnitPrice.HasValue)
            .ToList();
        var hasUnfrozenProducts = basket.LineItems.Any(li =>
            li.LineItemType == LineItemType.Product && li.ProductId.HasValue && !li.FrozenUnitPrice.HasValue);

        // If all product lines are frozen and neither country nor currency changed, keep the frozen market/tax state intact.
        if (frozenProductItems.Count > 0 && !hasUnfrozenProducts && !countryChanged && !currencyChanged)
        {
            return;
        }

        BasketPricingContextHelper.ClearMarket(basket, effectiveSettings.PricesIncludeTax);
        var protectedData = basket.GetProtectedExtendedData();
        var clearedOverride = protectedData.Remove(Constants.ExtendedDataKeys.PricesIncludeTaxOverride);
        clearedOverride |= protectedData.Remove(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride);
        if (clearedOverride)
        {
            basket.SetProtectedExtendedData(protectedData);
        }

        await RefreshBasketLineItemPricesAsync(
            basket,
            cancellationToken,
            forceCountryResolution: !string.IsNullOrWhiteSpace(normalizedCountry),
            repriceFrozenLines: countryChanged || currencyChanged);
    }

    /// <inheritdoc />
    async Task ILineQuantityService.SetQuantityAsync(
        Basket basket,
        LineItem line,
        int quantity,
        string? countryCode,
        CancellationToken cancellationToken)
    {
        var previousQuantity = line.Quantity;
        line.Quantity = quantity;

        // Re-resolve quantity-tiered Market / Fixed Price List / dynamic pricing
        if (line is { LineItemType: LineItemType.Product, ProductId: { } productId })
        {
            var product = await productService.GetProduct(
                new Products.Services.Parameters.GetProductParameters
                {
                    ProductId = productId,
                    IncludeProductRoot = true,
                    NoTracking = true
                },
                cancellationToken);
            if (line.FrozenUnitPrice.HasValue)
            {
                await RepriceFrozenLineForQuantityAsync(
                    basket,
                    line,
                    previousQuantity,
                    product,
                    countryCode ?? basket.ShippingAddress?.CountryCode,
                    cancellationToken);
            }
            else if (product != null)
            {
                line.Amount = product.GetEffectiveSalePricing().EffectivePrice;
                await ApplyResolvedUnitPriceAsync(
                    basket,
                    line,
                    product,
                    countryCode ?? basket.ShippingAddress?.CountryCode,
                    cancellationToken,
                    isRefresh: true);
            }
        }

        // Keep linked add-on quantities synchronized with their parent product line item
        foreach (var addon in basket.LineItems.Where(li => li.IsAddonLinkedToParent(line)))
        {
            addon.Quantity = quantity;
        }
    }

    /// <inheritdoc />
    public Task ResolveLineItemPriceAsync(
        Basket basket,
        LineItem lineItem,
        Products.Models.Product? product,
        string? countryCode,
        CancellationToken cancellationToken = default) =>
        ApplyResolvedUnitPriceAsync(basket, lineItem, product, countryCode, cancellationToken);

    private async Task<bool> RefreshBasketLineItemPricesAsync(
        Basket basket,
        CancellationToken ct,
        bool forceCountryResolution = false,
        bool repriceFrozenLines = false)
    {
        if (QuotedBasket.IsQuote(basket))
        {
            return false;
        }

        var changed = false;
        var prevMarketId = basket.MarketId;
        var prevPricesIncludeTax = basket.PricesIncludeTax;

        // Clear stale cross-currency PresentmentUnitPriceOverride on frozen items when basket currency changes
        // so frozen store-currency prices convert accurately via FX instead of charging a foreign currency number.
        foreach (var frozenLi in basket.LineItems.Where(li => li.FrozenUnitPrice.HasValue && li.PresentmentUnitPriceOverride.HasValue))
        {
            if (!DisplayCurrencyExtensions.HasMatchingPresentmentOverride(frozenLi, basket.Currency))
            {
                frozenLi.PresentmentUnitPriceOverride = null;
                frozenLi.PriceListId = null;
                frozenLi.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                changed = true;
            }
        }

        var thawedLines = repriceFrozenLines ? ThawLines(basket) : [];
        var productIds = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && !li.FrozenUnitPrice.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0)
        {
            return changed;
        }

        var products = (await productService.GetVariantsByIds(productIds, ct)).ToDictionary(p => p.Id);
        var resolvedResults = new List<ResolvedProductPrice>();
        foreach (var li in basket.LineItems.Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && !li.FrozenUnitPrice.HasValue))
        {
            if (!products.TryGetValue(li.ProductId!.Value, out var product))
            {
                continue;
            }

            var prevAmount = li.Amount;
            var prevOverride = li.PresentmentUnitPriceOverride;
            var prevPriceListId = li.PriceListId;
            var prevLinePricesIncludeTax = li.GetPricesIncludeTax(prevPricesIncludeTax);
            var prevIsSubscription = li.IsSubscriptionLine();
            var prevSellingPlanId = li.GetSellingPlanId();
            var prevSellingPlanDiscount = li.GetSellingPlanDiscount();
            var prevTrialDays = li.GetSubscriptionTrialDays();
            var prevZeroUpfront = li.IsZeroUpfrontTrialLine();
            var prevRecurringAmount = li.GetSubscriptionRecurringUnitAmount();

            var salePricing = product.GetEffectiveSalePricing();

            // Re-validate selling plan metadata so edited discount/trial terms take effect and
            // deactivated/unlinked plans are stripped before recalculating unit prices.
            if (sellingPlanService != null)
            {
                var spResolution = await sellingPlanService.ResolveSellingPlanForProductAsync(
                    product.ProductRootId,
                    prevSellingPlanId,
                    preloadedProductRoot: product.ProductRoot,
                    ct);
                if (spResolution.IsValid)
                {
                    li.ApplyResolvedSellingPlanMetadata(spResolution);
                }
                else
                {
                    li.ClearSubscriptionMetadata();
                    if (salePricing.CompareAtPrice == null)
                    {
                        li.OriginalAmount = null;
                    }
                }
            }

            li.Amount = salePricing.EffectivePrice;
            var resolved = await ApplyResolvedUnitPriceAsync(
                basket,
                li,
                product,
                basket.ShippingAddress?.CountryCode,
                ct,
                isRefresh: true,
                forceCountryResolution: forceCountryResolution,
                deferBasketContextUpdate: true);
            if (resolved != null)
            {
                resolvedResults.Add(resolved);
            }

            if (li.Amount != prevAmount ||
                li.PresentmentUnitPriceOverride != prevOverride ||
                li.PriceListId != prevPriceListId ||
                li.GetPricesIncludeTax(prevPricesIncludeTax) != prevLinePricesIncludeTax ||
                li.IsSubscriptionLine() != prevIsSubscription ||
                li.GetSellingPlanId() != prevSellingPlanId ||
                li.GetSellingPlanDiscount() != prevSellingPlanDiscount ||
                li.GetSubscriptionTrialDays() != prevTrialDays ||
                li.IsZeroUpfrontTrialLine() != prevZeroUpfront ||
                li.GetSubscriptionRecurringUnitAmount() != prevRecurringAmount)
            {
                changed = true;
            }
        }

        if (resolvedResults.Count > 0)
        {
            var effectiveSettings = await GetEffectiveSettingsAsync(ct);
            var resolvedCountry = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
                ? basket.ShippingAddress.CountryCode
                : effectiveSettings.DefaultShippingCountry;
            BasketPricingContextHelper.ApplyDeterministicBasketContext(
                basket,
                resolvedResults,
                effectiveSettings.PricesIncludeTax,
                allowExplicitCountryReset: !string.IsNullOrWhiteSpace(resolvedCountry));
        }

        if (thawedLines.Count > 0)
        {
            await FreezeLinesAgainAsync(thawedLines, products.Keys, ct);
            changed = true;
        }

        if (basket.MarketId != prevMarketId || basket.PricesIncludeTax != prevPricesIncludeTax)
        {
            changed = true;
        }

        return changed;
    }

    private async Task<(string? CanonicalJson, string? ErrorMessage)> ValidateCustomInputOptionsAsync(
        IReadOnlyCollection<Merchello.Core.Products.Models.ProductOption> customInputOptions,
        Dictionary<string, string>? submittedProperties,
        CancellationToken ct)
    {
        const int maxTotalKeys = 25;
        const int maxUnconfiguredValueLength = 1000;

        var rawProps = submittedProperties != null
            ? new Dictionary<string, string>(submittedProperties, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (rawProps.Count > maxTotalKeys)
        {
            return (null, $"A maximum of {maxTotalKeys} custom properties may be submitted per line item.");
        }

        var configuredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var opt in customInputOptions)
        {
            var key = !string.IsNullOrWhiteSpace(opt.Alias) ? opt.Alias.Trim() : (opt.Name?.Trim() ?? opt.Id.ToString("N"));
            var label = string.IsNullOrWhiteSpace(opt.Name) ? key : opt.Name.Trim();
            configuredKeys.Add(key);
            if (!string.IsNullOrWhiteSpace(opt.Name))
            {
                configuredKeys.Add(opt.Name.Trim());
            }

            var found = rawProps.TryGetValue(key, out var rawVal);
            if (!found && !string.IsNullOrWhiteSpace(opt.Name))
            {
                found = rawProps.TryGetValue(opt.Name.Trim(), out rawVal);
            }

            var value = rawVal?.Trim() ?? string.Empty;
            if (opt.IsRequired && string.IsNullOrEmpty(value))
            {
                return (null, $"Please provide a value for required option '{label}'.");
            }

            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            const int defaultConfiguredMaxLength = 2000;
            var effectiveMaxLength = opt.MaxLength.HasValue && opt.MaxLength.Value > 0
                ? opt.MaxLength.Value
                : defaultConfiguredMaxLength;
            if (value.Length > effectiveMaxLength)
            {
                return (null, $"'{label}' exceeds the maximum length of {effectiveMaxLength} characters.");
            }

            if (opt.InputType == Merchello.Core.Products.Models.OptionInputType.Number &&
                !decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                return (null, $"'{label}' must be a valid number.");
            }

            if (opt.InputType == Merchello.Core.Products.Models.OptionInputType.Date &&
                !DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            {
                return (null, $"'{label}' must be a valid date.");
            }

            if (opt.InputType == Merchello.Core.Products.Models.OptionInputType.FileUpload)
            {
                if (customLineItemFileService == null || !customLineItemFileService.IsValidToken(value))
                {
                    return (null, $"'{label}' must reference a valid uploaded file token.");
                }

                var ext = Path.GetExtension(value).ToLowerInvariant();
                if (opt.AllowedFileExtensions is { Count: > 0 })
                {
                    var allowedExts = opt.AllowedFileExtensions
                        .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (!allowedExts.Contains(ext))
                    {
                        return (null, $"Uploaded file extension '{ext}' is not allowed for '{label}'.");
                    }
                }

                var uploadedBytes = await customLineItemFileService.GetUploadSizeBytesAsync(value, ct);
                if (!uploadedBytes.HasValue)
                {
                    return (null, $"Uploaded file for '{label}' could not be found. Please re-upload.");
                }

                if (opt.MaxFileSizeBytes.HasValue && opt.MaxFileSizeBytes.Value > 0 && uploadedBytes.Value > opt.MaxFileSizeBytes.Value)
                {
                    return (null, $"Uploaded file for '{label}' exceeds the maximum permitted size.");
                }
            }

            if (!string.IsNullOrWhiteSpace(opt.ValidationRegex))
            {
                try
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(
                        value,
                        opt.ValidationRegex,
                        System.Text.RegularExpressions.RegexOptions.None,
                        TimeSpan.FromMilliseconds(100)))
                    {
                        return (null, $"'{label}' is not in the required format.");
                    }
                }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    return (null, $"'{label}' could not be validated.");
                }
                catch (ArgumentException)
                {
                    // Ignore malformed merchant regex rather than crashing storefront checkout
                }
            }

            sanitized[key] = value;
        }

        // Preserve additional non-configured storefront custom properties up to safe length caps while
        // rejecting reserved server-only keys.
        foreach (var kvp in rawProps)
        {
            var k = kvp.Key?.Trim();
            if (string.IsNullOrWhiteSpace(k) || configuredKeys.Contains(k))
            {
                continue;
            }

            if (k.StartsWith("_", StringComparison.Ordinal) ||
                ReservedExtendedDataKeys.Contains(k))
            {
                continue;
            }

            var v = kvp.Value?.Trim() ?? string.Empty;
            if (v.Length > maxUnconfiguredValueLength)
            {
                return (null, $"Custom property '{k}' exceeds the maximum length of {maxUnconfiguredValueLength} characters.");
            }

            if (customLineItemFileService != null && customLineItemFileService.IsValidToken(v))
            {
                return (null, $"File upload token is not permitted in unconfigured custom property '{k}'.");
            }

            if (v.Length > 0)
            {
                sanitized[k] = v;
            }
        }

        return (CustomAndProtectedPropertiesExtensions.SerializeCanonical(sanitized), null);
    }

    /// <inheritdoc />
    public async Task<Basket?> GetBasketByIdAsync(
        GetBasketByIdParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basketId = parameters.BasketId;

        using var scope = efCoreScopeProvider.CreateScope();
        var basket = await scope.ExecuteWithContextAsync(async db =>
            await db.Baskets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken));
        scope.Complete();
        return basket;
    }

    /// <inheritdoc />
    public async Task<GetEstimatedShippingResult> GetEstimatedShippingAsync(
        GetEstimatedShippingParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;

        if (basket.LineItems.Count == 0)
        {
            return GetEstimatedShippingResult.Fail("Basket is empty");
        }

        // Create minimal checkout session with shipping address (preserve postal code when country matches)
        var estimatedAddress = addressFactory.CreateCountryOnly(parameters.CountryCode, parameters.RegionCode);
        if (!string.IsNullOrWhiteSpace(basket.ShippingAddress?.PostalCode) &&
            (await GetEffectiveSettingsAsync(cancellationToken)).IsSameCountry(basket.ShippingAddress.CountryCode, parameters.CountryCode))
        {
            estimatedAddress.PostalCode = basket.ShippingAddress.PostalCode;
        }

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            ShippingAddress = estimatedAddress
        };

        // Get order groups with shipping options
        var groupingResult = await GetOrderGroupsAsync(
            new GetOrderGroupsParameters
            {
                Basket = basket,
                Session = session
            },
            cancellationToken);

        // OrderGroupingResult.Success requires Groups.Count > 0, so check Errors directly
        // to distinguish real grouping failures from digital-only baskets (0 groups, 0 errors).
        if (groupingResult.Errors.Count > 0)
        {
            return GetEstimatedShippingResult.Fail(groupingResult.Errors.First());
        }

        // Digital-only basket: no shipping groups required -> $0 estimated shipping
        if (groupingResult.Groups.Count == 0)
        {
            await CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = parameters.CountryCode,
                RegionCode = parameters.RegionCode,
                ShippingAmountOverride = 0m
            }, cancellationToken);

            return GetEstimatedShippingResult.Ok(0m, 0);
        }

        // Fail if any physical group has no available shipping options (e.g., postcode-blocked or destination-excluded)
        if (groupingResult.Groups.Any(g => g.AvailableShippingOptions.Count == 0))
        {
            return GetEstimatedShippingResult.Fail("No shipping options available for the selected destination");
        }

        // Auto-select cheapest option for each group
        var selections = ShippingAutoSelector.SelectOptions(groupingResult.Groups, ShippingAutoSelectStrategy.Cheapest);
        var estimatedShipping = ShippingAutoSelector.CalculateCombinedTotal(groupingResult.Groups, selections);

        // Update basket with estimated shipping so basket.Total is consistent
        await CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = parameters.CountryCode,
            RegionCode = parameters.RegionCode,
            ShippingAmountOverride = estimatedShipping
        }, cancellationToken);

        return GetEstimatedShippingResult.Ok(estimatedShipping, groupingResult.Groups.Count);
    }

    private static (decimal? RawShipping, decimal? RawTaxableShipping) GetStoredRawShippingOverrides(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        if (basket.IsShippingPending() ||
            !protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedShippingAmount, out var rawShippingStr) ||
            !decimal.TryParse(rawShippingStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var rawShipping))
        {
            return (null, null);
        }

        decimal? rawTaxableShipping = null;
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.RawQuotedTaxableShippingAmount, out var rawTaxableStr) &&
            decimal.TryParse(rawTaxableStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedTaxable))
        {
            rawTaxableShipping = Math.Clamp(parsedTaxable, 0m, Math.Max(0m, rawShipping));
        }

        return (Math.Max(0m, rawShipping), rawTaxableShipping);
    }

    private static bool IsDiscountLinkedToBasketItem(LineItem candidate, LineItem parentItem)
    {
        if (candidate.LineItemType != LineItemType.Discount)
        {
            return false;
        }

        var parentLineItemId = candidate.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            return parentLineItemId.Value == parentItem.Id;
        }

        return !string.IsNullOrEmpty(candidate.DependantLineItemSku) &&
               string.Equals(candidate.DependantLineItemSku, parentItem.Sku, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<string>> RefreshRecoveredBasketAsync(Basket basket, CancellationToken cancellationToken = default)
    {
        if (AgentBasket.IsAgentBasket(basket))
        {
            // The agent can still pay for it, at the total it was shown
            return [];
        }

        if (QuotedBasket.IsQuote(basket))
        {
            if (httpContextAccessor.HttpContext is { } httpContext &&
                Guid.TryParse(
                    httpContext.Request.Cookies[StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)],
                    out var replacedBasketId))
            {
                QuotedBasket.RememberOwnCart(
                    await GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = replacedBasketId }, cancellationToken),
                    httpContext,
                    _settings.Cookies,
                    storeContext);
            }

            await CalculateBasketAsync(
                new CalculateBasketParameters { Basket = basket, CountryCode = basket.ShippingAddress?.CountryCode },
                cancellationToken);
            await SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);
            return [];
        }

        var warnings = new List<string>();
        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var countryCode = !string.IsNullOrWhiteSpace(basket.ShippingAddress?.CountryCode)
            ? basket.ShippingAddress.CountryCode
            : effectiveSettings.DefaultShippingCountry ?? "US";

        // Respect active price freezes and thaw expired ones before re-evaluating catalog prices (M5)
        if (priceFreezerService != null)
        {
            await priceFreezerService.ThawPricesAsync(
                new ThawPricesParameters
                {
                    Basket = basket,
                    FreezeDurationMinutes = effectiveSettings.PriceFreezeDurationMinutes,
                    Force = !effectiveSettings.FreezeBasketPrices,
                    RefreshFromCatalog = false
                },
                cancellationToken);
        }

        var productIds = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        var pricesUpdated = false;
        if (productIds.Count > 0)
        {
            Dictionary<Guid, Product> currentProducts;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                currentProducts = await scope.ExecuteWithContextAsync(async db =>
                    await db.Products
                        .AsNoTracking()
                        .Include(p => p.ProductRoot)
                        .Where(p => productIds.Contains(p.Id))
                        .ToDictionaryAsync(p => p.Id, cancellationToken));
                scope.Complete();
            }

            foreach (var li in basket.LineItems.Where(i => i.LineItemType == LineItemType.Product && i.ProductId.HasValue))
            {
                if (!currentProducts.TryGetValue(li.ProductId!.Value, out var current))
                {
                    warnings.Add($"\"{li.GetProductRootName()}\" is no longer available.");
                    continue;
                }

                if (!current.AvailableForPurchase)
                {
                    warnings.Add($"\"{li.GetProductRootName()}\" is currently unavailable for purchase.");
                }

                // Do not overwrite active price-frozen lines (M5)
                if (li.FrozenUnitPrice.HasValue)
                {
                    continue;
                }

                // Do not overwrite active Google Auto Discount pricing (check both product line key & linked Discount line) (M12)
                var hasGoogleAutoDiscount =
                    li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.GoogleAutoDiscountCode) ||
                    basket.LineItems.Any(d =>
                        d.LineItemType == LineItemType.Discount &&
                        d.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsGoogleAutoDiscount, out var gadObj) &&
                        bool.TryParse(gadObj.UnwrapJsonElement()?.ToString(), out var isGad) && isGad &&
                        IsDiscountLinkedToBasketItem(d, li));
                if (hasGoogleAutoDiscount && !GoogleAutoDiscountPricing.FollowsPrice(li))
                {
                    continue;
                }

                var prevAmount = li.Amount;
                var prevOverride = li.PresentmentUnitPriceOverride;

                // Re-validate active selling plans and subscription-only rules on refresh so edited terms take effect
                // and deactivated/unlinked plans are stripped cleanly before recalculating unit prices.
                var currentSalePricing = current.GetEffectiveSalePricing();
                if (sellingPlanService != null)
                {
                    var existingSellingPlanId = li.GetSellingPlanId();
                    var spResolution = await sellingPlanService.ResolveSellingPlanForProductAsync(
                        current.ProductRootId,
                        existingSellingPlanId,
                        preloadedProductRoot: current.ProductRoot,
                        cancellationToken);
                    if (spResolution.IsValid)
                    {
                        li.ApplyResolvedSellingPlanMetadata(spResolution);
                    }
                    else
                    {
                        li.ClearSubscriptionMetadata();
                        if (currentSalePricing.CompareAtPrice == null)
                        {
                            li.OriginalAmount = null;
                        }
                        warnings.Add($"\"{li.GetProductRootName()}\": {spResolution.ErrorMessage ?? "The selected subscription plan is no longer available."}");
                    }
                }

                li.OriginalAmount ??= li.Amount;
                li.Amount = currentSalePricing.EffectivePrice;
                li.Cost = current.CostOfGoods;
                await ApplyResolvedUnitPriceAsync(
                    basket,
                    li,
                    current,
                    countryCode,
                    cancellationToken,
                    isRefresh: true);
                if (li.Amount != prevAmount || li.PresentmentUnitPriceOverride != prevOverride)
                {
                    pricesUpdated = true;
                }
            }
        }

        if (pricesUpdated)
        {
            warnings.Add("Some item prices have been updated to current store pricing.");
        }

        await CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode
        }, cancellationToken);

        if (checkoutDiscountService != null)
        {
            var refreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                basket,
                countryCode,
                cancellationToken);
            if (refreshResult.ResultObject != null)
            {
                basket = refreshResult.ResultObject;
            }

            foreach (var msg in refreshResult.Messages.Where(m => !string.IsNullOrWhiteSpace(m.Message)))
            {
                warnings.Add(msg.Message!);
            }
        }

        basket.DateUpdated = DateTime.UtcNow;
        await SaveBasketAsync(new SaveBasketParameters { Basket = basket }, cancellationToken);

        return warnings.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void StoreLastBasketWarnings(IEnumerable<ResultMessage>? messages)
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null || messages == null)
        {
            return;
        }

        var warningStrings = messages
            .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => m.Message!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (warningStrings.Count > 0)
        {
            httpContext.Items["merchello:LastBasketWarnings"] = warningStrings;
        }
    }

    private static bool DeliveryDatesEqual(
        Dictionary<Guid, DateTime>? left,
        Dictionary<Guid, DateTime>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (left == null || right == null)
        {
            return true;
        }

        foreach (var kvp in left)
        {
            if (!right.TryGetValue(kvp.Key, out var other) || kvp.Value.Date != other.Date)
            {
                return false;
            }
        }

        return true;
    }

    private const string AuthenticatedCustomerIdCacheKey = "merchello:AuthenticatedCustomerId";

    private async Task<Guid?> ResolveAuthenticatedCustomerIdAsync(
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (checkoutMemberService == null || customerService == null)
        {
            return null;
        }

        if (httpContext?.Items.TryGetValue(AuthenticatedCustomerIdCacheKey, out var cached) == true)
        {
            return cached as Guid?;
        }

        try
        {
            var memberKey = await checkoutMemberService.GetCurrentMemberKeyAsync(cancellationToken);
            Guid? customerId = null;
            if (memberKey.HasValue)
            {
                var customer = await customerService.GetByMemberKeyAsync(memberKey.Value, cancellationToken);
                customerId = customer?.Id;
            }

            if (httpContext != null)
            {
                httpContext.Items[AuthenticatedCustomerIdCacheKey] = customerId;
            }

            return customerId;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Unable to resolve authenticated customer ID for basket lookup.");
            return null;
        }
    }

    private static bool IsSubscriptionLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped is true ||
               (unwrapped is string s && bool.TryParse(s, out var parsed) && parsed);
    }

    private async Task<bool> IsGuestOnlyCheckoutPolicyAsync(CancellationToken cancellationToken)
    {
        if (_storeSettingsService == null)
        {
            return false;
        }

        var runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        return runtimeSettings.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly;
    }

    private async Task<bool> BasketRequiresMemberAccountAsync(Basket? basket, CancellationToken cancellationToken)
    {
        if (basket == null || basket.LineItems.Count == 0)
        {
            return false;
        }

        if (basket.LineItems.Any(IsSubscriptionLineItem))
        {
            return true;
        }

        return await BasketHasDigitalProductsAsync(
            new BasketHasDigitalProductsParameters { Basket = basket },
            cancellationToken);
    }

    private async Task<bool> LineItemRequiresMemberAccountAsync(LineItem lineItem, CancellationToken cancellationToken)
    {
        if (IsSubscriptionLineItem(lineItem))
        {
            return true;
        }

        if (lineItem.IncludesDownload())
        {
            return true;
        }

        if (lineItem.ProductId.HasValue)
        {
            var product = await productService.GetProduct(
                new Products.Services.Parameters.GetProductParameters
                {
                    ProductId = lineItem.ProductId.Value,
                    IncludeProductRoot = true,
                    NoTracking = true
                },
                cancellationToken);
            if (product?.ProductRoot?.IsDigitalProduct == true)
            {
                return true;
            }
        }

        return false;
    }
}


