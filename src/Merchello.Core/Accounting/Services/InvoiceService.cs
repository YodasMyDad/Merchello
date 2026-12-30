using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Helpers;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

public class InvoiceService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IShippingService shippingService,
    IShippingCostResolver shippingCostResolver,
    IShippingProviderManager shippingProviderManager,
    IInventoryService inventoryService,
    IOrderStatusHandler statusHandler,
    IPaymentService paymentService,
    ICustomerService customerService,
    Lazy<ICheckoutDiscountService> checkoutDiscountService,
    IMerchelloNotificationPublisher notificationPublisher,
    IExchangeRateCache exchangeRateCache,
    ICurrencyService currencyService,
    ILineItemService lineItemService,
    IDiscountService discountService,
    ITaxProviderManager taxProviderManager,
    InvoiceFactory invoiceFactory,
    OrderFactory orderFactory,
    LineItemFactory lineItemFactory,
    AddressFactory addressFactory,
    IOptions<MerchelloSettings> settings,
    ILogger<InvoiceService> logger,
    ITaxOrchestrationService? taxOrchestrationService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDiscountEngine? discountEngine = null,
    ITaxService? taxService = null,
    IInvoiceNumberGenerator? invoiceNumberGenerator = null,
    IPaymentProviderManager? paymentProviderManager = null,
    IWarehouseService? warehouseService = null,
    IStoreContext? storeContext = null,
    IPriceAdjusterPipeline? priceAdjusterPipeline = null,
    IDraftOrderService? draftOrderService = null,
    IPriceFreezerService? priceFreezerService = null,
    ISellingPlanService? sellingPlanService = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IProtocolSessionStore? protocolSessionStore = null) : IInvoiceService, ICheckoutInvoiceService, IInvoiceDeletionService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly IPaymentService _paymentService = paymentService;

    private const int MaxInvoiceNumberRetryAttempts = 5;
    private const int InvoiceKeptForPayment = -1;
    private const string ExplodedBundleComponentsExtendedDataKey = "Fulfilment:ExplodedBundleComponents";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InvoiceNumberLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GetInvoiceNumberLock(string prefix) =>
        InvoiceNumberLocks.GetOrAdd(prefix ?? string.Empty, _ => new SemaphoreSlim(1, 1));

    internal readonly record struct StockReleaseItem(
        Guid ProductId,
        Guid WarehouseId,
        int Quantity,
        Guid OrderId,
        Guid LineItemId);

    private readonly record struct StockReversalItem(
        Guid ProductId,
        Guid WarehouseId,
        int Quantity,
        Guid ShipmentId,
        Guid LineItemId);

    // The second of two calls returns when the notifications are sent, so its page can show what the handlers made
    private static readonly RequestLock DeferredNotificationLocks = new(1024, holdsBackNotifications: false);

    public Task<CrudResult<Invoice>> CreateOrderFromBasketAsync(
        Basket basket,
        CheckoutSession checkoutSession,
        InvoiceSource? source = null,
        CancellationToken cancellationToken = default,
        string? purchaseOrder = null,
        bool suppressNotifications = false) =>
        CreateOrderFromBasketInternalAsync(
            basket,
            checkoutSession,
            source,
            cancellationToken,
            purchaseOrder,
            suppressNotifications,
            enforceCreditLimitCustomerId: null);

    public Task<CrudResult<Invoice>> CreateOrderFromBasketWithCreditLimitAsync(
        Basket basket,
        CheckoutSession checkoutSession,
        Guid creditLimitCustomerId,
        InvoiceSource? source = null,
        CancellationToken cancellationToken = default,
        string? purchaseOrder = null,
        bool suppressNotifications = false) =>
        CreateOrderFromBasketInternalAsync(
            basket,
            checkoutSession,
            source,
            cancellationToken,
            purchaseOrder,
            suppressNotifications,
            enforceCreditLimitCustomerId: creditLimitCustomerId);

    private async Task<CrudResult<Invoice>> CreateOrderFromBasketInternalAsync(
        Basket basket,
        CheckoutSession checkoutSession,
        InvoiceSource? source,
        CancellationToken cancellationToken,
        string? purchaseOrder,
        bool suppressNotifications,
        Guid? enforceCreditLimitCustomerId)
    {
        Guid? linkedDraftOrderId = null;
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var rawDraftId) &&
            Guid.TryParse(rawDraftId, out var parsedDraftId) &&
            parsedDraftId != Guid.Empty)
        {
            linkedDraftOrderId = parsedDraftId;
        }

        // Serialize concurrent checkout attempts per basket (outer) and per DraftOrder (inner) so at most
        // one active invoice can ever be minted/settled for a basket or claim a draft's inventory holds.
        Task<CrudResult<Invoice>> ExecuteWithDraftLock() =>
            linkedDraftOrderId.HasValue
                ? DraftOrderLocks.ExecuteLockedAsync(
                    linkedDraftOrderId.Value,
                    () => CreateOrderFromDraftAsync(onHoldEnded => CreateOrderFromBasketCoreAsync(
                        basket,
                        checkoutSession,
                        source,
                        cancellationToken,
                        purchaseOrder,
                        suppressNotifications,
                        onHoldEnded,
                        enforceCreditLimitCustomerId)),
                    cancellationToken)
                : CreateOrderFromBasketCoreAsync(
                    basket,
                    checkoutSession,
                    source,
                    cancellationToken,
                    purchaseOrder,
                    suppressNotifications,
                    onDraftHoldEnded: null,
                    enforceCreditLimitCustomerId: enforceCreditLimitCustomerId);

        var isPaidByBuyer = protocolSessionStore != null &&
                            !IsAgentOrder(source) &&
                            AgentBasket.IsAgentBasket(basket);

        // The invoice's customer is set on the basket while discounts are evaluated. Put the basket's own customer back
        // afterwards: a guest who typed a member's email must not own a basket that looks like that member's.
        var basketCustomerId = basket.CustomerId;
        try
        {
            return await BasketCheckoutLocks.ExecuteLockedAsync<CrudResult<Invoice>>(
                basket.Id,
                isPaidByBuyer ? ExecuteForBuyerOfAgent : ExecuteWithDraftLock,
                cancellationToken);
        }
        finally
        {
            basket.CustomerId = basketCustomerId;
        }

        async Task<CrudResult<Invoice>> ExecuteForBuyerOfAgent()
        {
            // Every payment on the checkout page starts here, so this is where the agent stops being able to pay.
            var (claim, isRefused) = await PaymentClaims.ClaimForBuyerAsync(protocolSessionStore!, this, basket.Id, cancellationToken);
            if (isRefused)
            {
                var refused = new CrudResult<Invoice>();
                refused.AddErrorMessage(LatePaymentHandler.PaymentInFlightMessage);
                return refused;
            }

            if (claim == null)
            {
                return await ExecuteWithDraftLock();
            }

            source = claim.Source;
            if (string.IsNullOrWhiteSpace(checkoutSession.MarketingConsentSource))
            {
                checkoutSession.MarketingConsentSource = Constants.MarketingConsentSources.Checkout;
            }

            Invoice? invoice = null;
            try
            {
                var created = await ExecuteWithDraftLock();
                invoice = created.Success ? created.ResultObject : null;
                return created;
            }
            finally
            {
                await EndBuyerClaimAsync(claim, invoice);
            }
        }
    }

    /// <summary>
    /// The buyer keeps the session once there is an invoice to pay. Without one the agent can pay again.
    /// </summary>
    private async Task EndBuyerClaimAsync(BuyerCheckoutClaim claim, Invoice? invoice)
    {
        try
        {
            if (invoice != null)
            {
                await protocolSessionStore!.SetBuyerInvoiceAsync(claim, invoice.Id, CancellationToken.None);
            }
            else
            {
                await protocolSessionStore!.ReleaseBuyerClaimAsync(claim, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // The claim stays: the agent cannot pay, and the buyer still can.
            logger.LogError(ex, "Failed to update the agent session {SessionId} after creating its invoice.", claim.SessionId);
        }
    }

    private static bool IsAgentOrder(InvoiceSource? source) =>
        string.Equals(source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase);

    private async Task<Customer?> ResolveMemberLinkedCustomerAsync(Guid? customerId, CancellationToken cancellationToken)
    {
        if (customerId is not { } id || id == Guid.Empty)
        {
            return null;
        }

        var customer = await customerService.GetByIdAsync(id, cancellationToken);
        return customer is { MemberKey: not null, IsAnonymized: false } && !string.IsNullOrWhiteSpace(customer.Email)
            ? customer
            : null;
    }

    /// <summary>
    /// Makes the order of a draft order. The draft order lets go of its stock for it, and gets it back when no order is made.
    /// </summary>
    /// <param name="create">Makes the order, and tells which draft order let go of its stock.</param>
    private async Task<CrudResult<Invoice>> CreateOrderFromDraftAsync(Func<Action<DraftOrder>, Task<CrudResult<Invoice>>> create)
    {
        DraftOrder? held = null;
        CrudResult<Invoice>? result = null;
        try
        {
            result = await create(draft => held = draft);
            return result;
        }
        finally
        {
            if (held != null && draftOrderService != null && result?.ResultObject == null)
            {
                try
                {
                    await draftOrderService.RestoreInventoryHoldAsync(held, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to hold the stock of draft order {DraftOrderId} again after its order was not made", held.Id);
                }
            }
        }
    }

    private async Task<CrudResult<Invoice>> CreateOrderFromBasketCoreAsync(
        Basket basket,
        CheckoutSession checkoutSession,
        InvoiceSource? source = null,
        CancellationToken cancellationToken = default,
        string? purchaseOrder = null,
        bool suppressNotifications = false,
        Action<DraftOrder>? onDraftHoldEnded = null,
        Guid? enforceCreditLimitCustomerId = null)
    {
        var result = new CrudResult<Invoice>();
        var runtimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var invoiceNumberPrefix = runtimeSettings?.Merchello.InvoiceNumberPrefix ?? _settings.InvoiceNumberPrefix;
        var invoiceNumberTemplate = runtimeSettings?.Merchello.InvoiceNumberTemplate ?? _settings.InvoiceNumberTemplate;

        // Thaw any expired frozen basket line prices before creating the authoritative invoice
        if (priceFreezerService != null && basket.LineItems.Any(li => li.FrozenUnitPrice.HasValue))
        {
            var effectiveSettingsForFreeze = runtimeSettings?.Merchello ?? _settings;
            await priceFreezerService.ThawPricesAsync(new ThawPricesParameters
            {
                Basket = basket,
                FreezeDurationMinutes = effectiveSettingsForFreeze.PriceFreezeDurationMinutes,
                Force = !effectiveSettingsForFreeze.FreezeBasketPrices,
                RefreshFromCatalog = true
            }, cancellationToken);
        }

        // Detect linked DraftOrder from basket ProtectedExtendedDataJson
        Guid? linkedDraftOrderId = null;
        var basketProtectedData = basket.GetProtectedExtendedData();
        if (basketProtectedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var rawDraftId) &&
            Guid.TryParse(rawDraftId, out var parsedDraftId) &&
            parsedDraftId != Guid.Empty)
        {
            linkedDraftOrderId = parsedDraftId;
            source ??= new InvoiceSource
            {
                Type = Constants.InvoiceSources.Draft,
                DisplayName = "Draft Order"
            };
        }

        // The address comes from the checkout, the prices from the basket. The country picker of the shop, for example in
        // another tab, changes only the basket. Saving the address again prices it for the right country.
        if (!linkedDraftOrderId.HasValue &&
            !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode) &&
            !string.IsNullOrWhiteSpace(checkoutSession.ShippingAddress.CountryCode) &&
            !(runtimeSettings?.Merchello ?? _settings).IsSameCountry(basket.ShippingAddress.CountryCode, checkoutSession.ShippingAddress.CountryCode))
        {
            logger.LogWarning(
                "No order for basket {BasketId}: it is priced for {BasketCountry}, but goes to {DeliveryCountry}.",
                basket.Id,
                basket.ShippingAddress.CountryCode,
                checkoutSession.ShippingAddress.CountryCode);
            result.AddErrorMessage("The delivery country of your basket has changed. Please check your delivery address and try again.");
            return result;
        }

        // Validate billing email exists
        var billingEmail = checkoutSession.BillingAddress.Email;
        if (string.IsNullOrWhiteSpace(billingEmail))
        {
            result.AddErrorMessage("Billing email is required to create an invoice.");
            return result;
        }

        // Remember which customer the basket belongs to before matching by email
        var priorBasketCustomerId = basket.CustomerId;

        // The order keeps the digital parts that its bundles have now
        await BundleDigitalParts.MarkAsync(efCoreScopeProvider, basket.LineItems, cancellationToken);

        // Under GuestCheckoutPolicy.GuestOnly (for non-digital, non-subscription baskets), ignore any ambient
        // Umbraco member session so guest-only checkout never silently grants member tax exemption or account terms.
        var hasDigitalOrSubscriptionItems = basket.LineItems.Any(li =>
            li.IncludesDownload() || IsSubscriptionLineItem(li));
        var isEffectiveGuestOnly =
            runtimeSettings?.Checkout.GuestCheckoutPolicy == GuestCheckoutPolicy.GuestOnly &&
            !hasDigitalOrSubscriptionItems &&
            !string.Equals(source?.Type, Constants.InvoiceSources.Draft, StringComparison.OrdinalIgnoreCase);

        // A basket carries a customer only when it belongs to a signed-in member. That customer owns the order even
        // when the member's login email differs from the customer record. Everyone else is matched by billing email.
        // A draft payment link can be opened by anyone who holds it, so it never proves who the buyer is.
        var basketOwner = isEffectiveGuestOnly || linkedDraftOrderId.HasValue
            ? null
            : await ResolveMemberLinkedCustomerAsync(priorBasketCustomerId, cancellationToken);

        // Get or create customer from the basket's owner or the billing email
        var marketingSource = !string.IsNullOrWhiteSpace(checkoutSession.MarketingConsentSource)
            ? checkoutSession.MarketingConsentSource
            : (string.Equals(source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase)
                ? Constants.MarketingConsentSources.Ucp
                : Constants.MarketingConsentSources.Checkout);
        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = basketOwner?.Email ?? billingEmail,
            BillingAddress = checkoutSession.BillingAddress,
            IsFromAccountHolder = basketOwner != null,
            AcceptsMarketing = checkoutSession.AcceptsMarketing,
            UpdateMarketingPreference = checkoutSession.HasExplicitMarketingPreference ?? true,
            MarketingConsentSource = marketingSource,
            HonorDoubleOptIn = !string.Equals(source?.Type, Constants.InvoiceSources.Draft, StringComparison.OrdinalIgnoreCase)
        }, cancellationToken);

        var parsedProtectedExempt = false;
        var hasProtectedBasketTaxExemption =
            basketProtectedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawProtectedExempt) &&
            bool.TryParse(rawProtectedExempt, out parsedProtectedExempt);

        // Only grant Customer.TaxExempt on storefront checkout to authenticated member-linked customers
        // (prevents unauthenticated guests from claiming tax exemption by matching any B2B customer's email).
        // Explicit server-protected basket flags (e.g., backoffice-issued draft orders with TaxExempt=true or false)
        // take precedence so a merchant's explicit taxable quote is never overridden by customer.TaxExempt.
        var isVerifiedAccountOwner = !isEffectiveGuestOnly &&
            customer.MemberKey.HasValue &&
            priorBasketCustomerId == customer.Id;
        var applyCustomerTaxExemption = hasProtectedBasketTaxExemption
            ? parsedProtectedExempt
            : isVerifiedAccountOwner && customer.TaxExempt;

        // Set customer on basket for discount eligibility. The database may have matched the record of somebody else, with
        // almost the same address: it gives this buyer nothing.
        var isRecordOfBuyer = basketOwner != null || EmailAddressMatch.IsSame(customer.Email, billingEmail);
        basket.CustomerId = isRecordOfBuyer ? customer.Id : null;

        var requiresShipping = BasketRequiresShipping(basket);

        // Validate linked DraftOrder is still active, uncompleted, and unexpired before creating an invoice.
        // Also enforce single-active-invoice ownership on DraftOrder.ConvertedInvoiceId so concurrent tabs/devices
        // cannot double-invoice or double-charge a single draft payment link.
        DraftOrder? linkedDraft = null;
        QuoteTerms? quote = null;
        var isTaxAsQuoted = false;
        Guid? expectedPriorDraftInvoiceId = null;
        Guid? priorUnpaidDraftInvoiceId = null;
        if (linkedDraftOrderId.HasValue && draftOrderService != null)
        {
            linkedDraft = await draftOrderService.GetByIdAsync(linkedDraftOrderId.Value, cancellationToken);
            var quoteProblem = QuoteAvailability.GetProblem(linkedDraft);
            if (linkedDraft == null || quoteProblem != null)
            {
                result.AddErrorMessage(quoteProblem!);
                return result;
            }

            if (!DraftOrderQuoteFingerprint.BasketMatchesDraftQuote(basket, linkedDraft))
            {
                result.AddErrorMessage(QuoteAvailability.ChangedMessage);
                return result;
            }

            quote = QuotedBasket.GetTerms(basket) ?? QuoteTerms.From(linkedDraft, runtimeSettings?.Merchello ?? _settings);
            isTaxAsQuoted = await QuoteTax.PrepareInvoiceAsync(
                basket, quote, checkoutSession.ShippingAddress, taxService, taxProviderManager, cancellationToken);
            basketProtectedData = basket.GetProtectedExtendedData();

            expectedPriorDraftInvoiceId = linkedDraft.ConvertedInvoiceId;
            if (expectedPriorDraftInvoiceId.HasValue && expectedPriorDraftInvoiceId.Value != Guid.Empty)
            {
                Invoice? existingDraftInvoice;
                using (var priorDraftScope = efCoreScopeProvider.CreateScope())
                {
                    existingDraftInvoice = await priorDraftScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .Include(i => i.Orders)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == expectedPriorDraftInvoiceId.Value, cancellationToken));
                    priorDraftScope.Complete();
                }

                if (existingDraftInvoice != null && !existingDraftInvoice.IsDeleted && !existingDraftInvoice.IsCancelled)
                {
                    var hasSettledOrAuthorizedPayment = HasSuccessfulPayment(existingDraftInvoice.Payments);
                    // Same time-bounded rule as the unpaid invoice expiration job and the draft payment link:
                    // a stale pending marker (abandoned redirect) no longer blocks superseding the prior invoice.
                    var hasPendingRedirect = UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(existingDraftInvoice, DateTime.UtcNow);
                    var hasFulfilledOrders = (existingDraftInvoice.Orders ?? [])
                        .Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed);

                    if (hasSettledOrAuthorizedPayment || hasPendingRedirect || hasFulfilledOrders)
                    {
                        result.AddErrorMessage("This draft order already has an active payment in progress or has been completed.");
                        return result;
                    }

                    // Prior checkout invoice for this draft was never paid — allow superseding it atomically
                    priorUnpaidDraftInvoiceId = existingDraftInvoice.Id;
                }
            }
        }

        // Include BOTH this basket's own prior unpaid invoices AND any linked DraftOrder's active inventory hold
        // (and prior unpaid draft invoice) so scarce stock reserved for this buyer never self-deadlocks checkout.
        var releasableReservations = await GetReleasableUnpaidInvoiceReservationsCoreAsync(
            basket.Id,
            linkedDraftOrderId,
            priorUnpaidDraftInvoiceId,
            cancellationToken);

        // Defensively normalize add-on line item quantities to their parent standalone line item
        // and remove orphaned add-ons BEFORE shipping/discount evaluation so tampered add-on
        // quantities can never amplify order-level discounts or bypass required add-on fees.
        var standaloneParentItems = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard)
            .ToList();

        foreach (var addon in basket.LineItems.Where(li => li.LineItemType == LineItemType.Addon).ToList())
        {
            var parent = standaloneParentItems.FirstOrDefault(p => addon.IsAddonLinkedToParent(p));
            if (parent == null)
            {
                basket.LineItems.Remove(addon);
            }
            else if (addon.Quantity != parent.Quantity)
            {
                addon.Quantity = parent.Quantity;
            }
        }

        if (!linkedDraftOrderId.HasValue)
        {
            var productIdsForAddonValidation = standaloneParentItems
                .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList();

            if (productIdsForAddonValidation.Count > 0)
            {
                Dictionary<Guid, Products.Models.ProductRoot> rootsByProductId;
                using (var addonValidationScope = efCoreScopeProvider.CreateScope())
                {
                    rootsByProductId = await addonValidationScope.ExecuteWithContextAsync(async db =>
                        await db.Products
                            .AsNoTracking()
                            .Include(p => p.ProductRoot)
                            .Where(p => productIdsForAddonValidation.Contains(p.Id) && p.ProductRoot != null)
                            .ToDictionaryAsync(p => p.Id, p => p.ProductRoot!, cancellationToken));
                    addonValidationScope.Complete();
                }

                foreach (var productLine in standaloneParentItems.Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue))
                {
                    if (!rootsByProductId.TryGetValue(productLine.ProductId!.Value, out var root))
                    {
                        continue;
                    }

                    // Re-validate active selling plan / subscription-only constraints before creating the invoice
                    // so deactivated/unlinked plans or missing mandatory plans never leak stale terms into orders.
                    if (sellingPlanService != null)
                    {
                        var spResolution = await sellingPlanService.ResolveSellingPlanForProductAsync(
                            root.Id,
                            productLine.GetSellingPlanId(),
                            preloadedProductRoot: root,
                            cancellationToken);

                        if (!spResolution.IsValid)
                        {
                            result.AddErrorMessage(
                                spResolution.ErrorMessage ??
                                $"The selected subscription plan for '{productLine.Name}' is no longer available.");
                            return result;
                        }

                        productLine.ApplyResolvedSellingPlanMetadata(spResolution);
                    }

                    var requiredSelectAddons = root.ProductOptions
                        .Where(po => !po.IsVariant && po.InputType == Products.Models.OptionInputType.Select && po.IsRequired)
                        .ToList();

                    if (requiredSelectAddons.Count == 0)
                    {
                        continue;
                    }

                    var attachedAddons = basket.LineItems
                        .Where(li => li.IsAddonLinkedToParent(productLine))
                        .ToList();

                    foreach (var requiredOption in requiredSelectAddons)
                    {
                        var validValueIds = requiredOption.ProductOptionValues.Select(v => v.Id).ToHashSet();
                        var hasRequiredSelection = attachedAddons.Any(a =>
                        {
                            var rawOptionId = a.ExtendedData.TryGetValue("AddonOptionId", out var ao)
                                ? ao
                                : (a.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.OptionId, out var oid) ? oid : null);
                            var optIdStr = rawOptionId?.UnwrapJsonElement()?.ToString();
                            if (!Guid.TryParse(optIdStr, out var optId) || optId != requiredOption.Id)
                            {
                                return false;
                            }

                            if (validValueIds.Count == 0)
                            {
                                return true;
                            }

                            var rawValueId = a.ExtendedData.TryGetValue("AddonValueId", out var av)
                                ? av
                                : (a.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.OptionValueId, out var vid) ? vid : null);
                            var valIdStr = rawValueId?.UnwrapJsonElement()?.ToString();
                            return Guid.TryParse(valIdStr, out var valId) && validValueIds.Contains(valId);
                        });

                        if (!hasRequiredSelection)
                        {
                            var optionLabel = string.IsNullOrWhiteSpace(requiredOption.Name) ? "required add-on" : requiredOption.Name;
                            result.AddErrorMessage($"Required add-on '{optionLabel}' is missing for '{productLine.Name}'.");
                            return result;
                        }
                    }
                }
            }
        }

        // Get the warehouse shipping groups using the same logic used during checkout.
        // Pass this basket's own releasable unpaid reservations so warehouse selection does not
        // self-lock on the last remaining unit when superseding a prior unpaid checkout invoice.
        var shippingResult = requiresShipping
            ? await shippingService.GetShippingOptionsForBasket(
                new GetShippingOptionsParameters
                {
                    Basket = basket,
                    ShippingAddress = checkoutSession.ShippingAddress,
                    SelectedShippingOptions = checkoutSession.SelectedShippingOptions,
                    ReleasableReservations = releasableReservations,
                    FulfillmentMode = linkedDraft == null ? checkoutSession.FulfillmentMode : null,
                    SelectedPickupWarehouseId = linkedDraft == null ? checkoutSession.SelectedPickupWarehouseId : null
                },
                cancellationToken)
            : new ShippingSelectionResult
            {
                WarehouseGroups = [],
                SubTotal = basket.SubTotal,
                Tax = basket.Tax,
                Total = basket.Total
            };

        if (quote != null)
        {
            QuoteDelivery.Apply(quote, shippingResult, currencyService);
        }

        if (requiresShipping && !shippingResult.Success)
        {
            result.AddErrorMessage(string.Join("; ", shippingResult.Errors));
            return result;
        }

        if (requiresShipping && !shippingResult.WarehouseGroups.Any())
        {
            result.AddErrorMessage("No warehouse shipping groups found for basket. Cannot create order.");
            return result;
        }

        // Verify every physical product line item was completely allocated across warehouse groups
        if (requiresShipping)
        {
            var allocatedQtyByLineItem = shippingResult.WarehouseGroups
                .SelectMany(g => g.LineItems)
                .GroupBy(li => li.LineItemId)
                .ToDictionary(g => g.Key, g => g.Sum(li => li.Quantity));

            foreach (var physicalItem in basket.LineItems.Where(li => li.LineItemType == LineItemType.Product && !IsDigitalLineItem(li)))
            {
                var allocated = allocatedQtyByLineItem.GetValueOrDefault(physicalItem.Id, 0);
                if (allocated != physicalItem.Quantity)
                {
                    result.AddErrorMessage(
                        $"Unable to fulfill '{physicalItem.Name}': allocated {allocated} of {physicalItem.Quantity} required units.");
                    return result;
                }
            }
        }

        // Pre-validate stock availability before any further processing.
        // IMPORTANT: Use the allocated quantity from the warehouse group line item (not basket quantity).
        // For multi-warehouse fulfillment, a single basket line item may be split across multiple orders.
        // Exclude reservations currently held by this basket's own prior unpaid invoices, which will be
        // superseded and released inside the creation transaction before reserving stock for the new invoice.
        var stockValidationItems = shippingResult.WarehouseGroups
            .SelectMany(g => g.LineItems
                .Select(li => (li, bl: basket.LineItems.FirstOrDefault(bl => bl.Id == li.LineItemId)))
                .Where(x => x.bl?.ProductId != null && !IsDigitalLineItem(x.bl))
                .Select(x => (ProductId: x.bl!.ProductId!.Value, g.WarehouseId, x.li.Quantity)))
            .ToList();

        if (stockValidationItems.Count > 0)
        {
            var remainingReleasable = new Dictionary<(Guid ProductId, Guid WarehouseId), int>(releasableReservations);
            var netStockValidationItems = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();

            foreach (var item in stockValidationItems)
            {
                var key = (item.ProductId, item.WarehouseId);
                var netQuantity = item.Quantity;
                if (remainingReleasable.TryGetValue(key, out var releasableQty) && releasableQty > 0)
                {
                    var offset = Math.Min(netQuantity, releasableQty);
                    netQuantity -= offset;
                    remainingReleasable[key] = releasableQty - offset;
                }

                if (netQuantity > 0)
                {
                    netStockValidationItems.Add((item.ProductId, item.WarehouseId, netQuantity));
                }
            }

            if (netStockValidationItems.Count > 0)
            {
                var stockValidation = await inventoryService.ValidateBasketStockAsync(netStockValidationItems, cancellationToken);
                if (!stockValidation.IsValid)
                {
                    var errorMessages = stockValidation.UnavailableItems
                        .Select(i => $"{i.ProductName}: requested {i.Requested}, available {i.Available}");
                    result.AddErrorMessage("Stock unavailable: " + string.Join("; ", errorMessages));
                    return result;
                }
            }
        }

        // Calculate total shipping cost & delivery date surcharges from selected options before refreshing discounts
        // This ensures free shipping discounts have accurate shipping costs to work with
        // Also resolves auto-select fallback early so discounts see the exact same shipping total as order creation
        var basketFingerprint = QuotedShippingCost.ComputeBasketFingerprint(basket, checkoutSession.ShippingAddress);
        var totalShippingCost = 0m;
        var totalTaxableShippingCost = 0m;
        var deliveryDateSurchargesByGroup = new Dictionary<Guid, decimal>();
        var validatedDeliveryDatesByGroup = new Dictionary<Guid, DateTime>();
        var utcNowForDelivery = DateTime.UtcNow;
        if (requiresShipping)
        {
            foreach (var group in shippingResult.WarehouseGroups)
            {
                var selectionKey = ResolveShippingSelectionKey(group, checkoutSession);
                var (resolvedCost, _) = ResolveGroupShippingCostInStoreCurrency(group, selectionKey, checkoutSession, basketFingerprint);
                var selectedOptionInfo = group.AvailableShippingOptions
                    .FirstOrDefault(o => string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));

                var groupSurcharge = 0m;
                if (checkoutSession.SelectedDeliveryDates.TryGetValue(group.GroupId, out var selectedDate) &&
                    selectedOptionInfo != null &&
                    selectedOptionInfo.AllowsDeliveryDateSelection)
                {
                    var dateValidationError = ShippingOptionInfo.ValidateDeliveryDate(selectedOptionInfo, selectedDate, utcNowForDelivery);
                    if (dateValidationError != null)
                    {
                        result.AddErrorMessage(dateValidationError);
                        return result;
                    }

                    var dateAnswer = await ProviderDeliveryDateCheck.AskAsync(
                        shippingProviderManager,
                        new ProviderDeliveryDateQuestion
                        {
                            Basket = basket,
                            Session = checkoutSession,
                            GroupId = group.GroupId,
                            Option = selectedOptionInfo,
                            Date = selectedDate.Date,
                            StoreCurrencyCode = runtimeSettings?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode,
                            BasketFingerprint = basketFingerprint
                        },
                        _settings,
                        logger,
                        cancellationToken);
                    if (!dateAnswer.IsKnown)
                    {
                        result.AddErrorMessage(ProviderDeliveryDateAnswer.UnknownMessage);
                        return result;
                    }

                    if (!dateAnswer.IsAvailable)
                    {
                        result.AddErrorMessage($"The requested delivery date ({selectedDate:yyyy-MM-dd}) is no longer available.");
                        return result;
                    }

                    groupSurcharge = dateAnswer.Surcharge;
                    validatedDeliveryDatesByGroup[group.GroupId] = selectedDate.Date;
                    deliveryDateSurchargesByGroup[group.GroupId] = groupSurcharge;
                }

                if (resolvedCost.HasValue)
                {
                    var groupTotal = resolvedCost.Value + groupSurcharge;
                    totalShippingCost += groupTotal;
                    // A live rate that is missing right now was still quoted, and the quote knows whether it includes tax.
                    var ratesIncludeTax = selectedOptionInfo?.RatesIncludeTax
                        ?? (checkoutSession.QuotedShippingCosts.TryGetValue(group.GroupId, out var quoted) && quoted.RatesIncludeTax);
                    if (!ratesIncludeTax)
                    {
                        totalTaxableShippingCost += groupTotal;
                    }
                }
            }
        }

        // Update basket shipping total with resolved costs (preserving quoted draft shipping when locked)
        if (linkedDraftOrderId.HasValue &&
            basketProtectedData.TryGetValue(Constants.ExtendedDataKeys.DraftShippingAmount, out var rawDraftShip) &&
            decimal.TryParse(rawDraftShip, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedDraftShip))
        {
            totalShippingCost = Math.Max(0m, parsedDraftShip);
            totalTaxableShippingCost = totalShippingCost;
        }
        basket.Shipping = totalShippingCost;

        // Snapshot applied discount codes BEFORE refreshing so we can fail closed if any code
        // expired, hit a limit, or became invalid rather than silently charging full price.
        var appliedCodeDiscountsBeforeRefresh = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountCode) &&
                         li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId))
            .Select(li =>
            {
                var id = TryGetDiscountId(li);
                var code = li.ExtendedData[Constants.ExtendedDataKeys.DiscountCode].UnwrapJsonElement()?.ToString()?.Trim();
                return id.HasValue && !string.IsNullOrWhiteSpace(code) ? (Id: id.Value, Code: code) : ((Guid Id, string Code)?)null;
            })
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .DistinctBy(x => x.Id)
            .ToList();

        // NOW refresh promotional discounts with accurate shipping context (skip for draft-locked baskets
        // so automatic store promotions never stack onto merchant-quoted draft orders).
        var countryCode = checkoutSession.ShippingAddress.CountryCode ?? "US";
        if (!linkedDraftOrderId.HasValue)
        {
            var discountRefreshResult = await checkoutDiscountService.Value.RefreshPromotionalDiscountsAsync(
                basket,
                countryCode,
                requiresShipping ? totalShippingCost : 0m,
                requiresShipping ? totalTaxableShippingCost : 0m,
                cancellationToken);
            basket = discountRefreshResult.ResultObject ?? basket;

            if (appliedCodeDiscountsBeforeRefresh.Count > 0)
            {
                var survivingDiscountIds = basket.LineItems
                    .Where(li => li.LineItemType == LineItemType.Discount)
                    .Select(TryGetDiscountId)
                    .Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .ToHashSet();

                var strippedCodes = appliedCodeDiscountsBeforeRefresh
                    .Where(x => !survivingDiscountIds.Contains(x.Id))
                    .ToList();

                if (strippedCodes.Count > 0)
                {
                    var warningMessage = discountRefreshResult.Messages
                        .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                        ?.Message;

                    var codesText = string.Join(", ", strippedCodes.Select(x => $"'{x.Code}'"));
                    result.AddErrorMessage(
                        warningMessage ??
                        $"Discount code {codesText} is no longer valid and was removed. Please review your order total before continuing.");
                    return result;
                }
            }
        }

        var effectiveStoreCurrency = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : _settings.StoreCurrencyCode;
        var presentmentCurrency = basket.Currency ?? effectiveStoreCurrency;
        var storeCurrency = effectiveStoreCurrency;

        // Resolve FX quote BEFORE acquiring locks, reserving stock, or opening any SQLite write transaction
        // so outbound/cached rate lookups never block concurrent DB writers.
        ExchangeRateQuote? pricingQuote = null;
        if (!string.Equals(presentmentCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            pricingQuote = await exchangeRateCache.GetRateQuoteAsync(presentmentCurrency, storeCurrency, cancellationToken);

            if (pricingQuote == null || pricingQuote.Rate <= 0m)
            {
                result.AddErrorMessage($"No exchange rate available to create invoice in '{presentmentCurrency}' (store currency '{storeCurrency}').");
                return result;
            }
        }

        // Checked before any stock moves; the supersede below repeats the check inside the transaction.
        if (await GetPaymentHoldAsync(basket.Id, cancellationToken) is { } paymentHold)
        {
            result.AddErrorMessage(paymentHold.Message);
            return result;
        }

        // Release any temporary inventory hold on a linked Draft Order strictly AFTER shipping/discount/FX
        // validation passes and immediately before reserving invoice stock so the draft's own hold never
        // blocks checkout on the last unit while validation failures preserve the draft's hold.
        if (linkedDraftOrderId.HasValue && draftOrderService != null)
        {
            if (await draftOrderService.EndInventoryHoldAsync(linkedDraftOrderId.Value, cancellationToken) is { } held)
            {
                onDraftHoldEnded?.Invoke(held);
            }
        }

        // Pre-compute required physical stock reservations per (ProductId, WarehouseId) OUTSIDE any EFCoreScope
        // so InventoryService's own retry loop runs on clean fresh scopes and never poisons a parent transaction.
        var stockReservationRequests = shippingResult.WarehouseGroups
            .SelectMany(group => group.LineItems
                .Select(sli => (Group: group, ShippingLineItem: sli, BasketLineItem: basket.LineItems.FirstOrDefault(li => li.Id == sli.LineItemId)))
                .Where(x => x.BasketLineItem != null &&
                            x.BasketLineItem.ProductId.HasValue &&
                            x.ShippingLineItem.Quantity > 0 &&
                            OrderGoods.HoldsStock(x.BasketLineItem) &&
                            !IsDigitalLineItem(x.BasketLineItem))
                .Select(x => (
                    ProductId: x.BasketLineItem!.ProductId!.Value,
                    WarehouseId: x.Group.WarehouseId,
                    Quantity: x.ShippingLineItem.Quantity,
                    Name: x.BasketLineItem.Name ?? string.Empty)))
            .GroupBy(x => (x.ProductId, x.WarehouseId))
            .Select(g => (
                g.Key.ProductId,
                g.Key.WarehouseId,
                Quantity: g.Sum(x => x.Quantity),
                Name: g.First().Name))
            .ToList();

        var reservedStockItems = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
        var backorderedStockKeys = new HashSet<(Guid ProductId, Guid WarehouseId)>();
        var earlySupersededForBasket = false;

        foreach (var req in stockReservationRequests)
        {
            var isTracked = await inventoryService.IsStockTrackedAsync(req.ProductId, req.WarehouseId, cancellationToken);
            if (!isTracked)
            {
                continue;
            }

            var reservationResult = await inventoryService.ReserveStockDetailedAsync(
                req.ProductId,
                req.WarehouseId,
                req.Quantity,
                cancellationToken: cancellationToken);

            // If reservation failed because this customer's own stale unpaid invoice for the same basket
            // (or a prior unpaid checkout invoice for the same draft order) still holds the last unit(s),
            // supersede those stale unpaid invoices & release their stock cleanly outside any outer scope, then retry once.
            if (reservationResult.ResultObject?.Reserved != true && !earlySupersededForBasket &&
                (basket.Id != Guid.Empty || priorUnpaidDraftInvoiceId.HasValue))
            {
                earlySupersededForBasket = true;
                var releasedAny = await SupersedeStaleUnpaidInvoicesEarlyAsync(
                    basket.Id,
                    priorUnpaidDraftInvoiceId,
                    cancellationToken);
                if (releasedAny)
                {
                    reservationResult = await inventoryService.ReserveStockDetailedAsync(
                        req.ProductId,
                        req.WarehouseId,
                        req.Quantity,
                        cancellationToken: cancellationToken);
                }
            }

            if (reservationResult.ResultObject?.Reserved != true)
            {
                await ReleaseReservedStockCompensatingAsync(reservedStockItems, "checkout stock reservation rollback");
                var errorMessage = reservationResult.Messages.FirstOrDefault()?.Message ?? "Unknown error";
                result.AddErrorMessage($"Failed to reserve stock for order: Item '{req.Name}' - {errorMessage}");
                return result;
            }

            reservedStockItems.Add((req.ProductId, req.WarehouseId, req.Quantity));
            if (reservationResult.ResultObject.IsBackordered)
            {
                backorderedStockKeys.Add((req.ProductId, req.WarehouseId));
            }
        }

        // Preload promotional discounts referenced by the basket and acquire deterministic sorted per-discount
        // locks BEFORE opening the invoice creation scope, holding them until after scope.Complete() commits.
        var basketDiscountIds = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(TryGetDiscountId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        Dictionary<Guid, Discount> preloadedDiscounts = [];
        if (basketDiscountIds.Count > 0)
        {
            var loadedDiscounts = await discountService.GetByIdsAsync(basketDiscountIds, cancellationToken);
            preloadedDiscounts = loadedDiscounts.ToDictionary(d => d.Id);
        }

        // Preload payment method fee config and its applicable tax rate OUTSIDE the write EFCoreScope
        PaymentMethodSetting? selectedPaymentFeeSetting = null;
        string? selectedPaymentMethodDisplayName = null;
        decimal selectedPaymentFeeTaxRate = 0m;
        if (paymentProviderManager != null &&
            !string.IsNullOrWhiteSpace(checkoutSession.SelectedPaymentProviderAlias) &&
            !string.IsNullOrWhiteSpace(checkoutSession.SelectedPaymentMethodAlias))
        {
            var registeredProvider = await paymentProviderManager.GetProviderAsync(
                checkoutSession.SelectedPaymentProviderAlias,
                requireEnabled: true,
                cancellationToken);
            if (registeredProvider?.Setting != null)
            {
                var methodSetting = registeredProvider.Setting.MethodSettings
                    .FirstOrDefault(m =>
                        m.IsEnabled &&
                        string.Equals(m.MethodAlias, checkoutSession.SelectedPaymentMethodAlias, StringComparison.OrdinalIgnoreCase) &&
                        m.FeeType != PaymentFeeType.None &&
                        m.FeeAmount > 0m);

                if (methodSetting != null)
                {
                    selectedPaymentFeeSetting = methodSetting;
                    var methodDefinition = registeredProvider.Provider.GetAvailablePaymentMethods()
                        .FirstOrDefault(m => string.Equals(m.Alias, methodSetting.MethodAlias, StringComparison.OrdinalIgnoreCase));
                    selectedPaymentMethodDisplayName = methodSetting.DisplayNameOverride
                        ?? methodDefinition?.DisplayName
                        ?? methodSetting.MethodAlias;

                    if (!applyCustomerTaxExemption &&
                        methodSetting.FeeTaxGroupId is { } feeTaxGroupId &&
                        feeTaxGroupId != Guid.Empty &&
                        taxService != null)
                    {
                        var feeTaxCountry = checkoutSession.ShippingAddress.CountryCode;
                        var feeTaxState = checkoutSession.ShippingAddress.CountyState?.RegionCode;
                        if ((runtimeSettings?.Merchello.TaxCalculationSource ?? _settings.TaxCalculationSource) == TaxCalculationSource.Origin)
                        {
                            var originAddr = await ResolveOriginWarehouseAddressAsync(
                                shippingResult.WarehouseGroups.FirstOrDefault()?.WarehouseId ?? runtimeSettings?.DefaultWarehouseId,
                                runtimeSettings?.Merchello ?? _settings,
                                db: null,
                                cancellationToken);
                            if (!string.IsNullOrWhiteSpace(originAddr?.CountryCode))
                            {
                                feeTaxCountry = originAddr.CountryCode;
                                feeTaxState = originAddr.CountyState?.RegionCode;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(feeTaxCountry))
                        {
                            selectedPaymentFeeTaxRate = await taxService.GetApplicableRateAsync(
                                feeTaxGroupId,
                                feeTaxCountry,
                                feeTaxState,
                                cancellationToken);
                        }
                    }
                }
            }
        }

        Invoice? invoice = null;
        List<Order> orders = [];
        List<StockReleaseItem> supersededStockReleases = [];
        List<(Order Order, OrderStatus Before)> supersededOrders = [];
        List<StockHold> endedDraftHold = [];
        var scopeCommitted = false;

        try
        {
            // Phase 1 (outside locks and outside write scope): Preload read-only catalog/shipping/warehouse rows
            // in one short read scope, then construct the invoice/orders and run authoritative tax & adjuster
            // calculations (including external tax HTTP providers and shipping tax configuration lookups)
            // without holding DiscountUsageLocks, invoiceNumberLock, or an open SQLite write transaction.
            var resolvedSelectionKeysByGroup = new Dictionary<Guid, string>(shippingResult.WarehouseGroups.Count);
            var shippingOptionIds = new HashSet<Guid>();
            var pickupWarehouseIds = new HashSet<Guid>();
            var candidateOriginWarehouseIds = new HashSet<Guid>();

            foreach (var selKey in checkoutSession.SelectedShippingOptions.Values)
            {
                if (Shipping.Extensions.SelectionKeyExtensions.TryParse(selKey, out var optionId, out _, out _) && optionId.HasValue)
                {
                    shippingOptionIds.Add(optionId.Value);
                }
            }

            foreach (var group in shippingResult.WarehouseGroups)
            {
                var selectionKey = ResolveShippingSelectionKey(group, checkoutSession);
                resolvedSelectionKeysByGroup[group.GroupId] = selectionKey;

                if (group.WarehouseId != Guid.Empty)
                {
                    candidateOriginWarehouseIds.Add(group.WarehouseId);
                }

                if (Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(selectionKey, out var parsedPickupWhId))
                {
                    pickupWarehouseIds.Add(parsedPickupWhId);
                    candidateOriginWarehouseIds.Add(parsedPickupWhId);
                }
                else if (Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out var parsedOptId, out _, out _) && parsedOptId.HasValue)
                {
                    shippingOptionIds.Add(parsedOptId.Value);
                }
            }

            if (runtimeSettings?.DefaultWarehouseId is { } defaultWhId && defaultWhId != Guid.Empty)
            {
                candidateOriginWarehouseIds.Add(defaultWhId);
            }

            var productIds = basket.LineItems
                .Where(li => li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList();

            var groupedLineItemIds = shippingResult.WarehouseGroups
                .SelectMany(g => g.LineItems)
                .Select(li => li.LineItemId)
                .ToHashSet();

            // Ungrouped sellable items: digital products, custom line items (e.g. draft orders), and purchased gift cards
            var ungroupedProductItems = basket.LineItems
                .Where(li => ((li.LineItemType == LineItemType.Product && IsDigitalLineItem(li)) ||
                              li.LineItemType is LineItemType.Custom or LineItemType.GiftCard) &&
                             !groupedLineItemIds.Contains(li.Id))
                .ToList();

            Dictionary<Guid, ShippingOption> shippingOptions;
            Dictionary<Guid, Product> products;
            Dictionary<Guid, Warehouse> warehousesById;
            Guid fallbackWarehouseId = Guid.Empty;
            Address? fallbackOriginAddress = null;

            using (var prepReadScope = efCoreScopeProvider.CreateScope())
            {
                var prepData = await prepReadScope.ExecuteWithContextAsync(async db =>
                {
                    var loadedShippingOptions = shippingOptionIds.Count > 0
                        ? await db.ShippingOptions
                            .AsNoTracking()
                            .Include(so => so.Warehouse)
                            .Where(so => shippingOptionIds.Contains(so.Id))
                            .ToDictionaryAsync(so => so.Id, cancellationToken)
                        : new Dictionary<Guid, ShippingOption>();

                    var loadedProducts = productIds.Count > 0
                        ? await db.Products
                            .AsNoTracking()
                            .Include(p => p.ProductRoot)
                            .Where(p => productIds.Contains(p.Id))
                            .ToDictionaryAsync(p => p.Id, cancellationToken)
                        : new Dictionary<Guid, Product>();

                    var loadedWarehouses = candidateOriginWarehouseIds.Count > 0
                        ? await db.Warehouses
                            .AsNoTracking()
                            .Where(w => candidateOriginWarehouseIds.Contains(w.Id))
                            .ToDictionaryAsync(w => w.Id, cancellationToken)
                        : new Dictionary<Guid, Warehouse>();

                    Guid loadedFallbackWhId = Guid.Empty;
                    if (ungroupedProductItems.Count > 0 && shippingResult.WarehouseGroups.Count == 0)
                    {
                        var fallbackWh = await db.Warehouses
                            .AsNoTracking()
                            .FirstOrDefaultAsync(cancellationToken);
                        if (fallbackWh != null)
                        {
                            loadedFallbackWhId = fallbackWh.Id;
                            loadedWarehouses[fallbackWh.Id] = fallbackWh;
                        }
                    }

                    Address? loadedFallbackOrigin = loadedWarehouses.Values
                        .FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode))
                        ?.Address;

                    if (loadedFallbackOrigin == null)
                    {
                        var firstAnyWarehouse = await db.Warehouses
                            .AsNoTracking()
                            .FirstOrDefaultAsync(cancellationToken);
                        if (!string.IsNullOrWhiteSpace(firstAnyWarehouse?.Address?.CountryCode))
                        {
                            loadedFallbackOrigin = firstAnyWarehouse.Address;
                        }
                    }

                    return (
                        ShippingOptions: loadedShippingOptions,
                        Products: loadedProducts,
                        Warehouses: loadedWarehouses,
                        FallbackWarehouseId: loadedFallbackWhId,
                        FallbackOriginAddress: loadedFallbackOrigin);
                });
                prepReadScope.Complete();

                shippingOptions = prepData.ShippingOptions;
                products = prepData.Products;
                warehousesById = prepData.Warehouses;
                fallbackWarehouseId = prepData.FallbackWarehouseId;
                fallbackOriginAddress = prepData.FallbackOriginAddress;
            }

            // Only grant B2B account terms / payment-term due dates to verified member-linked account owners
            // (or explicitly backoffice-issued draft orders linked to that customer).
            var applyCustomerAccountTerms = customer.HasAccountTerms &&
                (isVerifiedAccountOwner || (linkedDraft != null && linkedDraft.CustomerId == customer.Id));

            var provisionalInvoiceReference = basket.Id != Guid.Empty
                ? $"CHK-{basket.Id:N}"
                : $"CHK-{Guid.NewGuid():N}";

            var preparedInvoice = invoiceFactory.CreateFromBasket(
                basket,
                provisionalInvoiceReference,
                checkoutSession.BillingAddress,
                checkoutSession.ShippingAddress,
                presentmentCurrency,
                storeCurrency,
                customer.Id,
                source,
                hasAccountTerms: applyCustomerAccountTerms,
                paymentTermsDays: applyCustomerAccountTerms ? customer.PaymentTermsDays : null,
                purchaseOrder: purchaseOrder);
            OrderPlacedWithoutAccount.MarkIfNeeded(
                preparedInvoice,
                customer,
                placedByAccountHolder: !linkedDraftOrderId.HasValue && priorBasketCustomerId == customer.Id,
                matchedByEmail: basketOwner == null ? billingEmail : null);

            // Copy promoted customer note, delivery instructions, and gift options from session/basket onto invoice.
            // Suppress courier delivery instructions on local pickup orders so stale shipping notes never leak.
            var isPickupCheckout = linkedDraft == null &&
                string.Equals(checkoutSession.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase);
            var effectiveCustomerNote = !string.IsNullOrWhiteSpace(checkoutSession.CustomerNote)
                ? checkoutSession.CustomerNote.Trim()
                : (!string.IsNullOrWhiteSpace(basket.CustomerNote) ? basket.CustomerNote.Trim() : null);
            var effectiveDeliveryInstructions = isPickupCheckout
                ? null
                : (!string.IsNullOrWhiteSpace(checkoutSession.DeliveryInstructions)
                    ? checkoutSession.DeliveryInstructions.Trim()
                    : (!string.IsNullOrWhiteSpace(basket.DeliveryInstructions) ? basket.DeliveryInstructions.Trim() : null));
            var effectiveIsGift = checkoutSession.IsGift || basket.IsGift;
            var effectiveGiftMessage = effectiveIsGift
                ? (!string.IsNullOrWhiteSpace(checkoutSession.GiftMessage)
                    ? checkoutSession.GiftMessage.Trim()
                    : (!string.IsNullOrWhiteSpace(basket.GiftMessage) ? basket.GiftMessage.Trim() : null))
                : null;

            preparedInvoice.CustomerNote = effectiveCustomerNote;
            preparedInvoice.DeliveryInstructions = effectiveDeliveryInstructions;
            preparedInvoice.IsGift = effectiveIsGift;
            preparedInvoice.GiftMessage = effectiveGiftMessage;

            if (applyCustomerTaxExemption)
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
                if (isRecordOfBuyer && !string.IsNullOrWhiteSpace(customer.TaxExemptionNumber))
                {
                    preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber] = customer.TaxExemptionNumber.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(checkoutSession.SelectedPaymentProviderAlias))
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias] =
                    checkoutSession.SelectedPaymentProviderAlias.Trim();
            }

            if (!string.IsNullOrWhiteSpace(checkoutSession.SelectedPaymentMethodAlias))
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias] =
                    checkoutSession.SelectedPaymentMethodAlias.Trim();
            }

            // Snapshot gross pricing, market, and culture metadata onto the invoice (Milestone P4).
            // The lines carry their own tax basis over from the basket.
            preparedInvoice.PricesIncludeTax = basket.GetPricesIncludeTax(
                runtimeSettings?.Merchello.PricesIncludeTax ?? _settings.PricesIncludeTax);

            if (basketProtectedData.TryGetValue(
                    Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var rawShipIncTaxOverride) &&
                bool.TryParse(rawShipIncTaxOverride, out var parsedShipIncTaxOverride))
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = parsedShipIncTaxOverride;
            }

            preparedInvoice.MarketId = basket.MarketId;
            preparedInvoice.Culture = !string.IsNullOrWhiteSpace(basket.Culture)
                ? basket.Culture
                : (isRecordOfBuyer && !string.IsNullOrWhiteSpace(customer.PreferredCulture)
                    ? customer.PreferredCulture
                    : System.Globalization.CultureInfo.CurrentUICulture.Name);

            if (linkedDraftOrderId.HasValue)
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.DraftOrderId] = linkedDraftOrderId.Value.ToString();
            }

            // A purchase order number on an order from checkout means that the buyer ordered on account. So the number that
            // staff put on the quote goes in a note, or an order that nobody paid would count as placed.
            if (linkedDraft?.PurchaseOrder?.Trim() is { Length: > 0 } quotedPurchaseOrder &&
                !string.Equals(quotedPurchaseOrder, preparedInvoice.PurchaseOrder?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                AddStaffNote(preparedInvoice, $"Purchase order number on draft order {linkedDraft.DraftNumber}: {quotedPurchaseOrder}");
            }

            // Persist upsell impressions from checkout session for conversion attribution
            if (checkoutSession.UpsellImpressions.Count > 0)
            {
                preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.UpsellImpressions] =
                    JsonSerializer.Serialize(checkoutSession.UpsellImpressions);
            }

            if (pricingQuote != null)
            {
                preparedInvoice.PricingExchangeRate = pricingQuote.Rate;
                preparedInvoice.PricingExchangeRateSource = pricingQuote.Source;
                preparedInvoice.PricingExchangeRateTimestampUtc = pricingQuote.TimestampUtc;
            }

            // Create one order per warehouse shipping group
            List<Order> preparedOrders = [];
            var preparationSucceeded = true;

            var basketLineItemsById = basket.LineItems.ToDictionary(li => li.Id);
            var effectiveShippingSettings = runtimeSettings?.Merchello ?? _settings;
            var shippingHomeTaxRatesByGroup = await Shipping.Services.ShippingGroupMetricsHelper.ResolveHomeTaxRatesByGroupAsync(
                basket,
                effectiveShippingSettings,
                taxService,
                cancellationToken);

            // Track cumulative allocated quantities and discount amounts per split basket line item
            // so rounding remainders are reconciled on the final split chunk with zero cent loss.
            var processedQuantityByBasketLineItem = new Dictionary<Guid, int>();
            var allocatedDiscountByKey = new Dictionary<(Guid DiscountLineItemId, Guid BasketLineItemId), decimal>();

            foreach (var group in shippingResult.WarehouseGroups)
            {
                var selectionKey = resolvedSelectionKeysByGroup[group.GroupId];

                var isLocalPickupSelection = Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(
                    selectionKey,
                    out var pickupWarehouseId);

                Guid? shippingOptionId = null;
                string? providerKey = null;
                string? serviceCode = null;

                if (!isLocalPickupSelection &&
                    !Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out shippingOptionId, out providerKey, out serviceCode))
                {
                    logger.LogWarning(
                        "No shipping options available for warehouse group {GroupId} (Warehouse: {WarehouseId})",
                        group.GroupId, group.WarehouseId);
                    result.AddErrorMessage("Unable to create order: no shipping method available for all items. Please go back and select shipping.");
                    preparationSucceeded = false;
                    break;
                }

                // Variables for order creation
                decimal baseShippingCost;
                Guid orderShippingOptionId;
                var orderFulfillmentType = ShipmentType.Parcel;
                string? orderProviderKey = null;
                string? orderServiceCode = null;
                string? orderServiceName = null;
                decimal? quotedShippingCost = null;
                DateTime? quotedAt = null;
                bool? isDeliveryDateGuaranteed = null;

                if (isLocalPickupSelection)
                {
                    var matchedPickupOption = group.AvailableShippingOptions.FirstOrDefault(o =>
                        o.IsLocalPickup &&
                        o.IsAvailable &&
                        o.PickupWarehouseId == pickupWarehouseId &&
                        string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));

                    warehousesById.TryGetValue(pickupWarehouseId, out var pickupWarehouse);

                    if (matchedPickupOption == null || pickupWarehouse == null || !pickupWarehouse.AllowLocalPickup)
                    {
                        logger.LogWarning(
                            "Local pickup warehouse {WarehouseId} is not available for group {GroupId}",
                            pickupWarehouseId, group.GroupId);
                        result.AddErrorMessage("Selected pickup location is no longer available. Please choose another location or shipping method.");
                        preparationSucceeded = false;
                        break;
                    }

                    orderFulfillmentType = ShipmentType.LocalPickup;
                    orderShippingOptionId = Guid.Empty;
                    orderProviderKey = Constants.Shipping.LocalPickupProviderKey;
                    orderServiceCode = pickupWarehouseId.ToString("N");
                    orderServiceName = string.IsNullOrWhiteSpace(pickupWarehouse.Name)
                        ? "Local Pickup"
                        : $"Local Pickup — {pickupWarehouse.Name}";
                    baseShippingCost = 0m;
                    quotedShippingCost = 0m;
                    quotedAt = DateTime.UtcNow;

                    // Ensure invoice shipping address reflects the pickup store address while preserving customer contact info
                    if (pickupWarehouse.Address != null)
                    {
                        preparedInvoice.ShippingAddress = new Address
                        {
                            Name = !string.IsNullOrWhiteSpace(checkoutSession.BillingAddress.Name)
                                ? checkoutSession.BillingAddress.Name
                                : pickupWarehouse.Name,
                            Company = pickupWarehouse.Name,
                            AddressOne = pickupWarehouse.Address.AddressOne,
                            AddressTwo = pickupWarehouse.Address.AddressTwo,
                            TownCity = pickupWarehouse.Address.TownCity,
                            CountyState = new CountyState
                            {
                                Name = pickupWarehouse.Address.CountyState?.Name,
                                RegionCode = pickupWarehouse.Address.CountyState?.RegionCode
                            },
                            PostalCode = pickupWarehouse.Address.PostalCode,
                            Country = pickupWarehouse.Address.Country,
                            CountryCode = pickupWarehouse.Address.CountryCode,
                            Email = checkoutSession.BillingAddress.Email ?? preparedInvoice.ShippingAddress.Email,
                            Phone = checkoutSession.BillingAddress.Phone ?? pickupWarehouse.Address.Phone
                        };
                    }
                }
                else if (shippingOptionId.HasValue)
                {
                    // Flat-rate ShippingOption selection
                    if (!shippingOptions.TryGetValue(shippingOptionId.Value, out var shippingOption))
                    {
                        logger.LogWarning("Shipping option {ShippingOptionId} not found for warehouse group {GroupId}",
                            shippingOptionId.Value, group.GroupId);
                        result.AddErrorMessage("Selected shipping option is no longer available. Please reselect shipping.");
                        preparationSucceeded = false;
                        break;
                    }

                    // Validate option is enabled, belongs to this warehouse, and is eligible in the group's available options
                    var matchedGroupOption = group.AvailableShippingOptions
                        .FirstOrDefault(o =>
                            o.ShippingOptionId == shippingOption.Id ||
                            string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));

                    if (!shippingOption.IsEnabled ||
                        (shippingOption.WarehouseId != Guid.Empty &&
                         group.WarehouseId != Guid.Empty &&
                         shippingOption.WarehouseId != group.WarehouseId) ||
                        matchedGroupOption == null)
                    {
                        logger.LogWarning(
                            "Shipping option {ShippingOptionId} (Enabled: {IsEnabled}, OptionWarehouse: {OptionWarehouse}) is not eligible for warehouse group {GroupId} (Warehouse: {GroupWarehouse})",
                            shippingOption.Id,
                            shippingOption.IsEnabled,
                            shippingOption.WarehouseId,
                            group.GroupId,
                            group.WarehouseId);
                        result.AddErrorMessage("Selected shipping option is no longer available. Please reselect shipping.");
                        preparationSucceeded = false;
                        break;
                    }

                    orderShippingOptionId = shippingOptionId.Value;
                    orderProviderKey = shippingOption.ProviderKey;
                    var groupMetrics = Shipping.Services.ShippingGroupMetricsHelper.ComputeGroupMetrics(
                        group.LineItems,
                        li => li.LineItemId,
                        li => li.Quantity,
                        li => li.Amount,
                        basket,
                        basketLineItemsById,
                        products,
                        storeCurrency,
                        currencyService,
                        effectiveShippingSettings.ReplacesHomeTax(checkoutSession.ShippingAddress.CountryCode),
                        shippingHomeTaxRatesByGroup);
                    var resolvedShippingCost = CalculateShippingCost(
                        shippingOption,
                        checkoutSession.ShippingAddress,
                        storeCurrency,
                        groupMetrics.WeightKg,
                        groupMetrics.NetSubTotal,
                        groupMetrics.TaxAmount,
                        groupMetrics.Quantity);
                    if (!resolvedShippingCost.HasValue)
                    {
                        logger.LogWarning(
                            "Shipping option {ShippingOptionId} is not available for address {Country}/{Region}/{PostalCode} in group {GroupId}",
                            shippingOption.Id,
                            checkoutSession.ShippingAddress.CountryCode,
                            checkoutSession.ShippingAddress.CountyState?.RegionCode,
                            checkoutSession.ShippingAddress.PostalCode,
                            group.GroupId);
                        result.AddErrorMessage("Selected shipping option is not available for your shipping address. Please reselect shipping.");
                        preparationSucceeded = false;
                        break;
                    }

                    // The price in the checkout, with the warehouse's markup, so it matches the display and the free shipping discounts
                    var storeShippingCost = ResolveGroupShippingCostInStoreCurrency(
                        group, selectionKey, checkoutSession, basketFingerprint).CostInStoreCurrency ?? Math.Max(0m, matchedGroupOption.Cost);
                    baseShippingCost = ConvertToPresentmentCurrency(
                        storeShippingCost,
                        pricingQuote,
                        presentmentCurrency);
                    isDeliveryDateGuaranteed = shippingOption.IsDeliveryDateGuaranteed;
                }
                else if (!string.IsNullOrEmpty(providerKey) && !string.IsNullOrEmpty(serviceCode))
                {
                    // Dynamic provider selection
                    orderShippingOptionId = Guid.Empty;
                    orderProviderKey = providerKey;
                    orderServiceCode = serviceCode;

                    // Get the shipping info from the group's available options
                    var dynamicOption = group.AvailableShippingOptions
                        .FirstOrDefault(o => string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));
                    orderServiceName = dynamicOption?.ServiceName ?? dynamicOption?.Name;

                    // Use the unified helper (honors lower of valid quoted rate vs live rate, matching SaveShippingSelectionsAsync and pre-discount total)
                    var (resolvedDynamicStoreCost, resolvedQuotedAt) = ResolveGroupShippingCostInStoreCurrency(
                        group,
                        selectionKey,
                        checkoutSession,
                        basketFingerprint);

                    if (resolvedDynamicStoreCost.HasValue)
                    {
                        baseShippingCost = ConvertToPresentmentCurrency(resolvedDynamicStoreCost.Value, pricingQuote, presentmentCurrency);
                        quotedShippingCost = resolvedDynamicStoreCost.Value;
                        quotedAt = resolvedQuotedAt ?? DateTime.UtcNow;
                    }
                    else
                    {
                        logger.LogWarning("No quoted cost found for dynamic shipping selection {SelectionKey} in group {GroupId}",
                            selectionKey, group.GroupId);
                        result.AddErrorMessage("Selected shipping rate has expired or is no longer available. Please reselect shipping.");
                        preparationSucceeded = false;
                        break;
                    }
                }
                else
                {
                    logger.LogWarning("Invalid shipping selection format for warehouse group {GroupId}: {SelectionKey}",
                        group.GroupId, selectionKey);
                    result.AddErrorMessage("Invalid shipping selection. Please reselect shipping.");
                    preparationSucceeded = false;
                    break;
                }

                // Infer service category from delivery time data (works for both flat-rate and dynamic)
                // Flat-rate options populate DaysFrom/DaysTo from ShippingOption.MinDeliveryDays/MaxDeliveryDays
                // Dynamic options populate from carrier API transit time responses
                var selectedOptionInfo = group.AvailableShippingOptions
                    .FirstOrDefault(o => o.SelectionKey == selectionKey);
                var orderServiceCategory = InferServiceCategory(selectedOptionInfo);

                // Check for validated delivery date selection and provider surcharge (H22)
                DateTime? requestedDeliveryDate = null;
                decimal? deliveryDateSurcharge = null;

                if (validatedDeliveryDatesByGroup.TryGetValue(group.GroupId, out var validatedDate))
                {
                    requestedDeliveryDate = validatedDate;
                    var storeSurcharge = deliveryDateSurchargesByGroup.GetValueOrDefault(group.GroupId, 0m);
                    deliveryDateSurcharge = ConvertToPresentmentCurrency(
                        storeSurcharge,
                        pricingQuote,
                        presentmentCurrency);
                }

                var orderTotalShippingCost = baseShippingCost + (deliveryDateSurcharge ?? 0m);

                var order = orderFactory.Create(
                    preparedInvoice.Id,
                    isLocalPickupSelection ? pickupWarehouseId : group.WarehouseId,
                    orderShippingOptionId,
                    orderTotalShippingCost);
                order.FulfillmentType = orderFulfillmentType;
                order.CustomPropertiesJson = basket.CustomPropertiesJson;
                order.ProtectedExtendedDataJson = basket.ProtectedExtendedDataJson;

                // Map the basket line items to order line items for this group
                // IMPORTANT: Use the allocated quantity from shippingLineItem (not basket quantity)
                // For multi-warehouse fulfillment, a single basket line item may be split across multiple orders
                List<LineItem> orderLineItems = [];
                foreach (var shippingLineItem in group.LineItems)
                {
                    var basketLineItem = basket.LineItems.FirstOrDefault(li => li.Id == shippingLineItem.LineItemId);
                    if (basketLineItem == null)
                    {
                        logger.LogWarning("Basket line item {LineItemId} not found", shippingLineItem.LineItemId);
                        continue;
                    }

                    // Get cost of goods from product and convert from store currency to presentment currency
                    var cost = 0m;
                    if (quote != null)
                    {
                        cost = ConvertToPresentmentCurrency(basketLineItem.Cost, pricingQuote, presentmentCurrency);
                    }
                    else if (basketLineItem.ProductId.HasValue &&
                        products.TryGetValue(basketLineItem.ProductId.Value, out var product))
                    {
                        cost = ConvertToPresentmentCurrency(product.CostOfGoods, pricingQuote, presentmentCurrency);
                    }

                    // Preserve exact fixed presentment Price List override when set for the invoice currency (zero reverse-FX rounding drift),
                    // otherwise convert line item amount from store currency to presentment currency.
                    var hasMatchingOverride = DisplayCurrencyExtensions.HasMatchingPresentmentOverride(basketLineItem, presentmentCurrency);
                    var unitPriceInPresentment = hasMatchingOverride
                        ? currencyService.Round(basketLineItem.PresentmentUnitPriceOverride!.Value, presentmentCurrency)
                        : ConvertToPresentmentCurrency(shippingLineItem.Amount, pricingQuote, presentmentCurrency);

                    var orderLineItem = lineItemFactory.CreateForOrder(
                        basketLineItem,
                        shippingLineItem.Quantity,
                        unitPriceInPresentment,
                        cost);
                    orderLineItem.OrderId = order.Id;
                    orderLineItem.PriceListId = hasMatchingOverride ? basketLineItem.PriceListId : null;
                    orderLineItem.PresentmentUnitPriceOverride = hasMatchingOverride ? basketLineItem.PresentmentUnitPriceOverride : null;
                    if (basketLineItem.OriginalAmount.HasValue)
                    {
                        orderLineItem.OriginalAmount = ConvertToPresentmentCurrency(
                            basketLineItem.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                    }

                    // Preserve exact recurring unit price in invoice presentment currency for Subscribe & Save and $0 free trials
                    var recurringStoreAmount = basketLineItem.GetSubscriptionRecurringUnitAmount();
                    if (recurringStoreAmount.HasValue)
                    {
                        var existingPresentmentRecurring = hasMatchingOverride
                            ? basketLineItem.GetSubscriptionRecurringPresentmentUnitAmount()
                            : null;
                        var recurringInPresentment = existingPresentmentRecurring.HasValue
                            ? currencyService.Round(existingPresentmentRecurring.Value, presentmentCurrency)
                            : ConvertToPresentmentCurrency(recurringStoreAmount.Value, pricingQuote, presentmentCurrency);
                        orderLineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount] = recurringInPresentment;
                    }

                    if (orderLineItem.ProductId.HasValue)
                    {
                        if (backorderedStockKeys.Contains((orderLineItem.ProductId.Value, order.WarehouseId)))
                        {
                            orderLineItem.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
                        }

                        if (products.TryGetValue(orderLineItem.ProductId.Value, out var productMeta))
                        {
                            LineItemFactory.SetReleaseFacts(orderLineItem.ExtendedData, productMeta.IsPreOrder, productMeta.ExpectedReleaseDateUtc);
                        }
                    }

                    orderLineItems.Add(orderLineItem);

                    // Attach any add-on (custom) items dependent on this product SKU
                    var dependentAddons = basket.LineItems
                        .Where(li => li.IsAddonLinkedToParent(basketLineItem))
                        .ToList();

                    foreach (var addon in dependentAddons)
                    {
                        // Convert add-on amount, cost, and original amount from store currency to presentment currency
                        var addonOrderLine = lineItemFactory.CreateAddonForOrder(
                            addon,
                            shippingLineItem.Quantity,
                            GetAddonPrice(addon, pricingQuote, presentmentCurrency));
                        addonOrderLine.OrderId = order.Id;
                        addonOrderLine.Cost = ConvertToPresentmentCurrency(addonOrderLine.Cost, pricingQuote, presentmentCurrency);
                        if (addon.OriginalAmount.HasValue)
                        {
                            addonOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                addon.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                        }
                        addonOrderLine.SetParentLineItemId(orderLineItem.Id);
                        orderLineItems.Add(addonOrderLine);

                        // Preserve any discounts linked directly to this add-on line item so invoice totals match checkout
                        var addonDiscounts = basket.LineItems
                            .Where(li => li.LineItemType == LineItemType.Discount &&
                                         (li.GetParentLineItemId() == addon.Id ||
                                          (!li.GetParentLineItemId().HasValue &&
                                           !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                           !string.IsNullOrEmpty(addon.Sku) &&
                                           string.Equals(li.DependantLineItemSku, addon.Sku, StringComparison.OrdinalIgnoreCase))))
                            .ToList();

                        foreach (var addonDiscount in addonDiscounts)
                        {
                            var addonDiscountOrderLine = CreateOrderDiscountLineItem(
                                addonDiscount,
                                linkedOrderLineItem: addonOrderLine,
                                orderSubTotal: 0m,
                                allocatedQuantity: shippingLineItem.Quantity,
                                originalQuantity: Math.Max(1, addon.Quantity),
                                pricingQuote,
                                presentmentCurrency);
                            addonDiscountOrderLine.OrderId = order.Id;
                            addonDiscountOrderLine.SetParentLineItemId(addonOrderLine.Id);
                            if (addonDiscount.OriginalAmount.HasValue)
                            {
                                addonDiscountOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                    addonDiscount.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                            }
                            SyncPromotionalFixedDiscountMetadata(addonDiscountOrderLine);
                            orderLineItems.Add(addonDiscountOrderLine);
                        }
                    }

                    // Attach any discount line items dependent on this product
                    // Match by ParentLineItemId first, falling back to non-empty DependantLineItemSku
                    var dependentDiscounts = basket.LineItems
                        .Where(li => li.LineItemType == LineItemType.Discount &&
                                     (li.GetParentLineItemId() == basketLineItem.Id ||
                                      (!li.GetParentLineItemId().HasValue &&
                                       !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                       !string.IsNullOrEmpty(basketLineItem.Sku) &&
                                       li.DependantLineItemSku == basketLineItem.Sku)))
                        .ToList();

                    var previousProcessedQty = processedQuantityByBasketLineItem.GetValueOrDefault(basketLineItem.Id, 0);
                    var newProcessedQty = previousProcessedQty + shippingLineItem.Quantity;
                    processedQuantityByBasketLineItem[basketLineItem.Id] = newProcessedQty;
                    var isSplitLineItem = shippingLineItem.Quantity < basketLineItem.Quantity;
                    var isFinalSplitChunk = isSplitLineItem && newProcessedQty >= basketLineItem.Quantity;

                    foreach (var discountLineItem in dependentDiscounts)
                    {
                        var discountOrderLine = CreateOrderDiscountLineItem(
                            discountLineItem,
                            linkedOrderLineItem: orderLineItem,
                            orderSubTotal: 0m,
                            allocatedQuantity: shippingLineItem.Quantity,
                            originalQuantity: basketLineItem.Quantity,
                            pricingQuote,
                            presentmentCurrency);

                        // Reconcile split-order discount rounding residual on the final split chunk
                        // so the sum across split orders matches the exact full-line discount.
                        if (isSplitLineItem)
                        {
                            var discountKey = (discountLineItem.Id, basketLineItem.Id);
                            if (isFinalSplitChunk)
                            {
                                var totalExpectedDiscount = CalculateExpectedFullLineDiscountAmount(
                                    discountLineItem,
                                    orderLineItem.Amount,
                                    basketLineItem.Quantity,
                                    pricingQuote,
                                    presentmentCurrency);
                                var alreadyAllocated = allocatedDiscountByKey.GetValueOrDefault(discountKey, 0m);
                                var remainder = currencyService.Round(totalExpectedDiscount - alreadyAllocated, presentmentCurrency);
                                discountOrderLine.Amount = totalExpectedDiscount <= 0m
                                    ? Math.Min(0m, remainder)
                                    : Math.Max(0m, remainder);
                            }

                            allocatedDiscountByKey[discountKey] =
                                allocatedDiscountByKey.GetValueOrDefault(discountKey, 0m) + discountOrderLine.Amount;
                        }

                        discountOrderLine.OrderId = order.Id;
                        discountOrderLine.SetParentLineItemId(orderLineItem.Id);
                        if (discountLineItem.OriginalAmount.HasValue)
                        {
                            discountOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                discountLineItem.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                        }
                        SyncPromotionalFixedDiscountMetadata(discountOrderLine);
                        orderLineItems.Add(discountOrderLine);
                    }
                }

                order.RequestedDeliveryDate = requestedDeliveryDate;
                order.IsDeliveryDateGuaranteed = isDeliveryDateGuaranteed;
                order.DeliveryDateSurcharge = deliveryDateSurcharge;
                order.LineItems = orderLineItems;

                // Set dynamic provider fields
                order.ShippingProviderKey = orderProviderKey;
                order.ShippingServiceCode = orderServiceCode;
                order.ShippingServiceName = orderServiceName;
                order.ShippingServiceCategory = orderServiceCategory;
                order.QuotedShippingCost = quotedShippingCost;
                order.QuotedAt = quotedAt;

                preparedOrders.Add(order);
            }

            if (preparationSucceeded && ungroupedProductItems.Count > 0)
            {
                var targetOrder = preparedOrders.FirstOrDefault();
                if (targetOrder == null)
                {
                    if (fallbackWarehouseId == Guid.Empty)
                    {
                        result.AddErrorMessage("No warehouse available for order creation.");
                        preparationSucceeded = false;
                    }
                    else
                    {
                        var initialShipping = linkedDraft != null
                            ? currencyService.Round(Math.Max(0m, linkedDraft.ShippingAmount), presentmentCurrency)
                            : 0m;
                        targetOrder = orderFactory.Create(preparedInvoice.Id, fallbackWarehouseId, Guid.Empty, initialShipping);
                        targetOrder.CustomPropertiesJson = basket.CustomPropertiesJson;
                        targetOrder.ProtectedExtendedDataJson = basket.ProtectedExtendedDataJson;
                        var isGiftCardOnly = ungroupedProductItems.All(li => li.LineItemType == LineItemType.GiftCard);
                        var isCustomOnly = ungroupedProductItems.All(li => li.LineItemType == LineItemType.Custom);
                        targetOrder.ShippingProviderKey = isGiftCardOnly ? "giftcard" : (isCustomOnly ? "custom" : "digital");
                        targetOrder.ShippingServiceCode = targetOrder.ShippingProviderKey;
                        targetOrder.ShippingServiceName = isGiftCardOnly
                            ? "Gift card delivery"
                            : isCustomOnly
                                ? (initialShipping > 0m ? "Quoted shipping" : "Standard fulfillment")
                                : "Digital delivery";
                        preparedOrders.Add(targetOrder);
                    }
                }

                if (preparationSucceeded && targetOrder != null)
                {
                    foreach (var basketLineItem in ungroupedProductItems)
                    {
                        var cost = 0m;
                        if (quote != null)
                        {
                            cost = ConvertToPresentmentCurrency(basketLineItem.Cost, pricingQuote, presentmentCurrency);
                        }
                        else if (basketLineItem.ProductId.HasValue &&
                            products.TryGetValue(basketLineItem.ProductId.Value, out var product))
                        {
                            cost = ConvertToPresentmentCurrency(product.CostOfGoods, pricingQuote, presentmentCurrency);
                        }

                        var hasMatchingUngroupedOverride = DisplayCurrencyExtensions.HasMatchingPresentmentOverride(basketLineItem, presentmentCurrency);
                        var ungroupedUnitPriceInPresentment = hasMatchingUngroupedOverride
                            ? currencyService.Round(basketLineItem.PresentmentUnitPriceOverride!.Value, presentmentCurrency)
                            : ConvertToPresentmentCurrency(basketLineItem.Amount, pricingQuote, presentmentCurrency);

                        var orderLineItem = lineItemFactory.CreateForOrder(
                            basketLineItem,
                            basketLineItem.Quantity,
                            ungroupedUnitPriceInPresentment,
                            cost);
                        orderLineItem.OrderId = targetOrder.Id;
                        orderLineItem.PriceListId = hasMatchingUngroupedOverride ? basketLineItem.PriceListId : null;
                        orderLineItem.PresentmentUnitPriceOverride = hasMatchingUngroupedOverride ? basketLineItem.PresentmentUnitPriceOverride : null;
                        if (basketLineItem.LineItemType == LineItemType.GiftCard)
                        {
                            // Purchased gift cards are non-taxable at point of sale (tax applies upon redemption)
                            orderLineItem.IsTaxable = false;
                            orderLineItem.TaxRate = 0m;
                        }
                        if (basketLineItem.OriginalAmount.HasValue)
                        {
                            orderLineItem.OriginalAmount = ConvertToPresentmentCurrency(
                                basketLineItem.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                        }

                        // Preserve exact recurring unit price in invoice presentment currency for Subscribe & Save and $0 free trials
                        var recurringStoreAmount = basketLineItem.GetSubscriptionRecurringUnitAmount();
                        if (recurringStoreAmount.HasValue)
                        {
                            var existingPresentmentRecurring = hasMatchingUngroupedOverride
                                ? basketLineItem.GetSubscriptionRecurringPresentmentUnitAmount()
                                : null;
                            var recurringInPresentment = existingPresentmentRecurring.HasValue
                                ? currencyService.Round(existingPresentmentRecurring.Value, presentmentCurrency)
                                : ConvertToPresentmentCurrency(recurringStoreAmount.Value, pricingQuote, presentmentCurrency);
                            orderLineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount] = recurringInPresentment;
                        }

                        targetOrder.LineItems!.Add(orderLineItem);

                        var dependentAddons = basket.LineItems
                            .Where(li => li.IsAddonLinkedToParent(basketLineItem))
                            .ToList();

                        foreach (var addon in dependentAddons)
                        {
                            var addonOrderLine = lineItemFactory.CreateAddonForOrder(
                                addon,
                                basketLineItem.Quantity,
                                GetAddonPrice(addon, pricingQuote, presentmentCurrency));
                            addonOrderLine.OrderId = targetOrder.Id;
                            addonOrderLine.Cost = ConvertToPresentmentCurrency(addonOrderLine.Cost, pricingQuote, presentmentCurrency);
                            if (addon.OriginalAmount.HasValue)
                            {
                                addonOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                    addon.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                            }
                            addonOrderLine.SetParentLineItemId(orderLineItem.Id);
                            targetOrder.LineItems.Add(addonOrderLine);

                            var addonDiscounts = basket.LineItems
                                .Where(li => li.LineItemType == LineItemType.Discount &&
                                             (li.GetParentLineItemId() == addon.Id ||
                                              (!li.GetParentLineItemId().HasValue &&
                                               !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                               !string.IsNullOrEmpty(addon.Sku) &&
                                               string.Equals(li.DependantLineItemSku, addon.Sku, StringComparison.OrdinalIgnoreCase))))
                                .ToList();

                            foreach (var addonDiscount in addonDiscounts)
                            {
                                var addonDiscountOrderLine = CreateOrderDiscountLineItem(
                                    addonDiscount,
                                    linkedOrderLineItem: addonOrderLine,
                                    orderSubTotal: 0m,
                                    allocatedQuantity: basketLineItem.Quantity,
                                    originalQuantity: Math.Max(1, addon.Quantity),
                                    pricingQuote,
                                    presentmentCurrency);
                                addonDiscountOrderLine.OrderId = targetOrder.Id;
                                addonDiscountOrderLine.SetParentLineItemId(addonOrderLine.Id);
                                if (addonDiscount.OriginalAmount.HasValue)
                                {
                                    addonDiscountOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                        addonDiscount.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                                }
                                SyncPromotionalFixedDiscountMetadata(addonDiscountOrderLine);
                                targetOrder.LineItems.Add(addonDiscountOrderLine);
                            }
                        }

                        var dependentDiscounts = basket.LineItems
                            .Where(li => li.LineItemType == LineItemType.Discount &&
                                         (li.GetParentLineItemId() == basketLineItem.Id ||
                                          (!li.GetParentLineItemId().HasValue &&
                                           !string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                           !string.IsNullOrEmpty(basketLineItem.Sku) &&
                                           li.DependantLineItemSku == basketLineItem.Sku)))
                            .ToList();

                        foreach (var discountLineItem in dependentDiscounts)
                        {
                            var discountOrderLine = CreateOrderDiscountLineItem(
                                discountLineItem,
                                linkedOrderLineItem: orderLineItem,
                                orderSubTotal: 0m,
                                allocatedQuantity: basketLineItem.Quantity,
                                originalQuantity: basketLineItem.Quantity,
                                pricingQuote,
                                presentmentCurrency);
                            discountOrderLine.OrderId = targetOrder.Id;
                            discountOrderLine.SetParentLineItemId(orderLineItem.Id);
                            if (discountLineItem.OriginalAmount.HasValue)
                            {
                                discountOrderLine.OriginalAmount = ConvertToPresentmentCurrency(
                                    discountLineItem.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                            }
                            SyncPromotionalFixedDiscountMetadata(discountOrderLine);
                            targetOrder.LineItems.Add(discountOrderLine);
                        }
                    }
                }
            }

            if (preparationSucceeded && !preparedOrders.Any())
            {
                result.AddErrorMessage("No orders were created from basket. Check shipping selections.");
                preparationSucceeded = false;
            }

            if (preparationSucceeded)
            {
                // Preserve merchant-quoted Draft Order shipping total faithfully on the created order(s)
                if (linkedDraft != null && basketProtectedData.ContainsKey(Constants.ExtendedDataKeys.DraftShippingAmount))
                {
                    var quotedDraftShipping = currencyService.Round(Math.Max(0m, linkedDraft.ShippingAmount), presentmentCurrency);
                    foreach (var preparedOrder in preparedOrders)
                    {
                        preparedOrder.ShippingCost = preparedOrder == preparedOrders[0] ? quotedDraftShipping : 0m;
                        preparedOrder.DeliveryDateSurcharge = null;
                    }
                }

                // Add order-level discounts (not linked to specific products/add-ons) to the first order
                // These are discounts like "10% off entire order" that apply to the whole basket
                var orderLevelDiscounts = basket.LineItems
                    .Where(li => li.LineItemType == LineItemType.Discount &&
                                 string.IsNullOrEmpty(li.DependantLineItemSku) &&
                                 !li.GetParentLineItemId().HasValue)
                    .ToList();

                var firstOrderLineItems = preparedOrders[0].LineItems;
                if (orderLevelDiscounts.Count > 0 && firstOrderLineItems != null)
                {
                    var orderProductsSubTotal = preparedOrders
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                        .Sum(li => currencyService.Round(li.Amount * li.Quantity, presentmentCurrency));

                    foreach (var discountLineItem in orderLevelDiscounts)
                    {
                        var orderDiscountLine = CreateOrderDiscountLineItem(
                            discountLineItem,
                            linkedOrderLineItem: null,
                            orderSubTotal: orderProductsSubTotal,
                            allocatedQuantity: 1,
                            originalQuantity: 1,
                            pricingQuote,
                            presentmentCurrency);
                        orderDiscountLine.OrderId = preparedOrders[0].Id;
                        if (quote != null && QuotedBasket.IsQuoteDiscount(discountLineItem))
                        {
                            orderDiscountLine.Amount = -quote.Discount;
                        }
                        if (discountLineItem.OriginalAmount.HasValue)
                        {
                            orderDiscountLine.OriginalAmount = ConvertToPresentmentCurrency(
                                discountLineItem.OriginalAmount.Value, pricingQuote, presentmentCurrency);
                        }
                        SyncPromotionalFixedDiscountMetadata(orderDiscountLine);
                        firstOrderLineItems.Add(orderDiscountLine);
                    }
                }

                preparedInvoice.Orders = preparedOrders;

                var primaryOriginWarehouseId = preparedOrders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId
                    ?? runtimeSettings?.DefaultWarehouseId;
                Address? preloadedOriginAddress = null;
                if (primaryOriginWarehouseId.HasValue &&
                    warehousesById.TryGetValue(primaryOriginWarehouseId.Value, out var primaryOriginWh) &&
                    !string.IsNullOrWhiteSpace(primaryOriginWh.Address?.CountryCode))
                {
                    preloadedOriginAddress = primaryOriginWh.Address;
                }
                else
                {
                    preloadedOriginAddress = fallbackOriginAddress;
                }

                // Add payment method processing fee line item (if configured on the selected payment method)
                if (selectedPaymentFeeSetting != null && selectedPaymentFeeSetting.FeeAmount is > 0m && preparedOrders.Count > 0 && preparedOrders[0].LineItems != null)
                {
                    decimal feeAmountInPresentment;
                    if (selectedPaymentFeeSetting.FeeType == PaymentFeeType.FixedAmount)
                    {
                        feeAmountInPresentment = ConvertToPresentmentCurrency(
                            selectedPaymentFeeSetting.FeeAmount.Value,
                            pricingQuote,
                            presentmentCurrency);
                    }
                    else
                    {
                        // Compute pre-fee payable total using centralized line rates first so percentage surcharge
                        // matches basket calculation without triggering redundant billable external tax API calls.
                        var preFeeError = await RecalculateInvoiceTotalsAsync(
                            preparedInvoice,
                            preparedOrders,
                            cancellationToken,
                            db: null,
                            skipExternalTaxProvider: true,
                            preloadedOriginAddress: preloadedOriginAddress,
                            quote: quote,
                            isTaxAsQuoted: isTaxAsQuoted);
                        if (!string.IsNullOrWhiteSpace(preFeeError))
                        {
                            result.AddErrorMessage(preFeeError);
                            preparationSucceeded = false;
                            feeAmountInPresentment = 0m;
                        }
                        else
                        {
                            feeAmountInPresentment = currencyService.Round(
                                Math.Max(0m, preparedInvoice.Total) * (selectedPaymentFeeSetting.FeeAmount.Value / 100m),
                                presentmentCurrency);
                        }
                    }

                    if (preparationSucceeded && feeAmountInPresentment > 0m)
                    {
                        var isFeeTaxable = !applyCustomerTaxExemption &&
                            selectedPaymentFeeSetting.FeeTaxGroupId is { } tgId &&
                            tgId != Guid.Empty &&
                            selectedPaymentFeeTaxRate > 0m;
                        var feeSku = !string.IsNullOrWhiteSpace(selectedPaymentFeeSetting.FeeSku)
                            ? selectedPaymentFeeSetting.FeeSku.Trim()
                            : $"PAYFEE-{selectedPaymentFeeSetting.MethodAlias.ToUpperInvariant()}";
                        var feeName = string.IsNullOrWhiteSpace(selectedPaymentMethodDisplayName)
                            ? "Payment Fee"
                            : $"{selectedPaymentMethodDisplayName} Payment Fee";

                        var paymentFeeLineItem = lineItemFactory.CreatePaymentFee(
                            preparedOrders[0].Id,
                            feeName,
                            feeSku,
                            feeAmountInPresentment,
                            isFeeTaxable,
                            isFeeTaxable ? selectedPaymentFeeTaxRate : 0m,
                            selectedPaymentFeeSetting.FeeTaxGroupId,
                            checkoutSession.SelectedPaymentProviderAlias!,
                            selectedPaymentFeeSetting.MethodAlias);
                        preparedOrders[0].LineItems!.Add(paymentFeeLineItem);
                    }
                }

                // Calculate pre-adjuster invoice totals first OUTSIDE any write scope/locks so IPriceAdjusters
                // receive clean pre-adjuster amounts and external tax HTTP / shipping tax config calls never hold SQLite locks.
                var paymentFeePercentage = selectedPaymentFeeSetting is { FeeType: PaymentFeeType.Percentage } ? selectedPaymentFeeSetting.FeeAmount : null;
                var hasPriceAdjusterPipeline = priceAdjusterPipeline != null && quote == null && preparedOrders.Count > 0 && preparedOrders[0].LineItems != null;
                if (preparationSucceeded)
                {
                    var initialRecalcError = await RecalculateInvoiceTotalsAsync(
                        preparedInvoice,
                        preparedOrders,
                        cancellationToken,
                        db: null,
                        skipExternalTaxProvider: hasPriceAdjusterPipeline,
                        preloadedOriginAddress: preloadedOriginAddress,
                        quote: quote,
                        isTaxAsQuoted: isTaxAsQuoted,
                        paymentFeePercentage: paymentFeePercentage);
                    if (!string.IsNullOrWhiteSpace(initialRecalcError))
                    {
                        result.AddErrorMessage(initialRecalcError);
                        preparationSucceeded = false;
                    }
                }

                // Run pre-tax IPriceAdjuster pipeline before final totals calculation so Basket.Total == Invoice.Total
                var appliedPriceAdjustments = new List<PriceAdjustment>();
                var shownAdjustments = ShownPriceAdjustments.Read(basket);
                if (preparationSucceeded && hasPriceAdjusterPipeline)
                {
                    var orderLines = preparedOrders.SelectMany(o => o.LineItems ?? []).ToList();
                    var priceAdjustments = shownAdjustments?.PriceAdjustments
                        ?? await priceAdjusterPipeline!.ApplyPriceAdjustersAsync(CreateAdjusterContext(), cancellationToken);
                    var adjustmentLines = PriceAdjustmentLines.Create(
                        priceAdjustments,
                        shownAdjustments?.TaxRate ?? PriceAdjustmentLines.GetTaxRate(orderLines, preparedInvoice.PricesIncludeTax, applyCustomerTaxExemption),
                        preparedOrders[0].Id,
                        lineItemFactory,
                        amount => ConvertToPresentmentCurrency(amount, pricingQuote, presentmentCurrency));
                    appliedPriceAdjustments.AddRange(priceAdjustments.Where(a => a.Amount != 0m));
                    foreach (var adjustmentLine in adjustmentLines)
                    {
                        preparedOrders[0].LineItems!.Add(adjustmentLine);
                    }
                }

                // Run the single authoritative tax calculation pass OUTSIDE any write scope/locks
                if (preparationSucceeded && hasPriceAdjusterPipeline)
                {
                    var recalcError = await RecalculateInvoiceTotalsAsync(
                        preparedInvoice,
                        preparedOrders,
                        cancellationToken,
                        db: null,
                        skipExternalTaxProvider: false,
                        preloadedOriginAddress: preloadedOriginAddress,
                        paymentFeePercentage: paymentFeePercentage);
                    if (!string.IsNullOrWhiteSpace(recalcError))
                    {
                        result.AddErrorMessage(recalcError);
                        preparationSucceeded = false;
                    }
                }

                // Run post-tax IAmountAdjuster pipeline after totals calculation (e.g., charity round-up, tender credit)
                if (preparationSucceeded && priceAdjusterPipeline != null && quote == null)
                {
                    var amountAdjustments = shownAdjustments?.AmountAdjustments
                        ?? await priceAdjusterPipeline.ApplyAmountAdjustersAsync(CreateAdjusterContext(), cancellationToken);
                    if (amountAdjustments.Count > 0)
                    {
                        appliedPriceAdjustments.AddRange(amountAdjustments);
                        var netAmountDeltaPresentment = ConvertToPresentmentCurrency(
                            amountAdjustments.Sum(a => a.Amount),
                            pricingQuote,
                            presentmentCurrency);
                        preparedInvoice.Total = Math.Max(0m, currencyService.Round(preparedInvoice.Total + netAmountDeltaPresentment, presentmentCurrency));
                        preparedInvoice.ExtendedData[Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount] =
                            netAmountDeltaPresentment.ToString(CultureInfo.InvariantCulture);
                    }
                }

                PriceAdjusterContext CreateAdjusterContext() => new()
                {
                    Basket = basket,
                    CurrencyCode = storeCurrency,
                    CountryCode = checkoutSession.ShippingAddress.CountryCode,
                    RegionCode = checkoutSession.ShippingAddress.CountyState?.RegionCode,
                    SubTotal = ConvertFromPresentmentToStore(preparedInvoice.SubTotal, pricingQuote, storeCurrency),
                    Shipping = ConvertFromPresentmentToStore(preparedOrders.Sum(o => o.ShippingCost), pricingQuote, storeCurrency),
                    Tax = ConvertFromPresentmentToStore(preparedInvoice.Tax, pricingQuote, storeCurrency),
                    PaymentFee = ConvertFromPresentmentToStore(preparedInvoice.PaymentFee ?? 0m, pricingQuote, storeCurrency),
                    Total = ConvertFromPresentmentToStore(preparedInvoice.Total, pricingQuote, storeCurrency)
                };

                if (preparationSucceeded)
                {
                    if (quote != null && !isTaxAsQuoted && QuoteTax.DescribeChange(quote, preparedInvoice, currencyService) is { } taxChange)
                    {
                        AddStaffNote(preparedInvoice, taxChange);
                    }

                    if (appliedPriceAdjustments.Count > 0)
                    {
                        preparedInvoice.ExtendedData["AppliedPriceAdjustments"] = JsonSerializer.Serialize(appliedPriceAdjustments);
                    }

                    ApplyPricingRateToStoreAmounts(preparedInvoice, preparedOrders);
                    BasketInvoiceAmountComparer.RememberBasket(basket, preparedInvoice);

                    // Stamp active StoreId onto invoice and child orders before validation notifications
                    // so handlers see the true StoreId on non-default stores (null on unpersisted default store).
                    var stampStoreId = basket.StoreId ?? storeContext?.GetStampStoreId();
                    preparedInvoice.StoreId ??= stampStoreId;
                    foreach (var o in preparedOrders)
                    {
                        o.StoreId ??= preparedInvoice.StoreId;
                    }
                }
            }

            // Handlers may read or write anything, so they run before the locks and the write transaction of phase 2
            var expectedInvoiceNumber = string.Empty;
            if (preparationSucceeded)
            {
                expectedInvoiceNumber = await GetExpectedInvoiceNumberAsync(invoiceNumberPrefix, invoiceNumberTemplate, cancellationToken);
                preparedInvoice.InvoiceNumber = expectedInvoiceNumber;
                preparationSucceeded = await PublishSavingAsync();
            }

            // Phase 2 (short atomic write transaction): acquire DiscountUsageLocks + invoiceNumberLock,
            // generate the sequential invoice number, supersede prior unpaid invoices, enforce/stage discount
            // usages, persist, and atomically claim any linked DraftOrder.
            if (preparationSucceeded)
            {
                var stampStoreId = preparedInvoice.StoreId;
                using var discountLockLease = await DiscountUsageLocks.AcquireLocksAsync(basketDiscountIds, cancellationToken);
                var invoiceNumberLock = GetInvoiceNumberLock(invoiceNumberPrefix);
                await invoiceNumberLock.WaitAsync(cancellationToken);
                try
                {
                    var lostToAnotherWrite = false;
                    var hasOwnNumber = preparedInvoice.InvoiceNumber != expectedInvoiceNumber;
                    for (var attempt = 0; attempt < MaxInvoiceNumberRetryAttempts; attempt++)
                    {
                        if (lostToAnotherWrite)
                        {
                            lostToAnotherWrite = false;
                            await Task.Delay(Random.Shared.Next(20, 100) * attempt, cancellationToken);
                        }

                        using var scope = efCoreScopeProvider.CreateScope();
                        try
                        {
                            var (createdInvoice, createdOrders, pendingSupersededReleases) =
                                await scope.ExecuteWriteWithContextAsync<(Invoice? Invoice, List<Order> Orders, List<StockReleaseItem> PendingSupersededReleases)>(async db =>
                                {
                                    // Acquire cross-node trade-credit lock FIRST (lock order: customer credit -> invoice -> order)
                                    // and verify live balance before generating numbers, superseding invoices, or committing.
                                    if (enforceCreditLimitCustomerId is { } creditCustomerId)
                                    {
                                        await CustomerCreditDbLock.LockAsync(db, creditCustomerId, cancellationToken);
                                        var creditError = await CustomerCreditDbLock.CheckLimitAsync(
                                            db,
                                            _paymentService,
                                            currencyService,
                                            storeContext,
                                            preparedInvoice.StoreCurrencyCode ?? runtimeSettings?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode,
                                            creditCustomerId,
                                            preparedInvoice.BasketId,
                                            invoiceToPayId: null,
                                            additionalStoreExposure: preparedInvoice.TotalInStoreCurrency ?? preparedInvoice.Total,
                                            cancellationToken);
                                        if (creditError != null)
                                        {
                                            result.AddErrorMessage(creditError);
                                            return (null, [], []);
                                        }
                                    }

                                    // Generate next invoice number using configured generator/template (unique index prevents duplicates).
                                    // A number that a handler chose is kept, unless it is taken.
                                    if (!hasOwnNumber)
                                    {
                                        preparedInvoice.InvoiceNumber = await GenerateNextInvoiceNumberAsync(
                                            db,
                                            invoiceNumberPrefix,
                                            invoiceNumberTemplate,
                                            cancellationToken);
                                    }

                                    // Supersede older unpaid checkout invoices for this basket (and any prior unpaid invoice on the linked DraftOrder)
                                    // collecting their stock releases to run AFTER scope.Complete() so InventoryService never nests inside this transaction.
                                    // Abort immediately if the basket already has a paid/confirmed invoice or was deleted after checkout.
                                    supersededOrders.Clear();
                                    endedDraftHold = [];
                                    var (supersededIds, pendingReleases, blockedReason) = await SupersedePreviousUnpaidInvoicesAsync(
                                        db,
                                        preparedInvoice.BasketId,
                                        preparedInvoice.Id,
                                        preparedInvoice.InvoiceNumber,
                                        cancellationToken,
                                        extraInvoiceIdToSupersede: priorUnpaidDraftInvoiceId,
                                        cancelledOrders: supersededOrders);

                                    if (blockedReason != null)
                                    {
                                        result.AddErrorMessage(blockedReason);
                                        return (null, [], []);
                                    }

                                    // Atomically enforce and stage promotional discount usage limits BEFORE persisting/committing
                                    // (DiscountUsageLocks are held outside this scope until after commit).
                                    var discountAmounts = CollectDiscountAmounts(preparedOrders);
                                    foreach (var (discountId, amount) in discountAmounts.OrderBy(kvp => kvp.Key))
                                    {
                                        if (!preloadedDiscounts.TryGetValue(discountId, out var discount))
                                        {
                                            discount = await db.Discounts.AsNoTracking().FirstOrDefaultAsync(d => d.Id == discountId, cancellationToken);
                                        }

                                        if (discount == null)
                                        {
                                            logger.LogWarning(
                                                "Discount usage not recorded for invoice {InvoiceId}: discount {DiscountId} not found.",
                                                preparedInvoice.Id,
                                                discountId);
                                            continue;
                                        }

                                        var staged = await DiscountService.TryStageUsageInDbContextAsync(
                                            db,
                                            discountId,
                                            preparedInvoice.Id,
                                            preparedInvoice.CustomerId,
                                            preparedInvoice.BillingAddress?.Email,
                                            amount,
                                            discount.TotalUsageLimit,
                                            discount.PerCustomerUsageLimit,
                                            supersededIds,
                                            logger,
                                            cancellationToken,
                                            firstOrderOnly: discount.FirstOrderOnly,
                                            storeId: preparedInvoice.StoreId,
                                            basketId: preparedInvoice.BasketId,
                                            isDefaultStore: storeContext?.IsDefaultStore ?? true,
                                            shippingEmail: preparedInvoice.ShippingAddress?.Email);

                                        if (!staged)
                                        {
                                            var label = !string.IsNullOrWhiteSpace(discount.Code) ? discount.Code : discount.Name;
                                            var reason = discount.FirstOrderOnly
                                                ? $"Discount '{label}' is valid for first-time orders only or has reached its usage limit."
                                                : $"Discount '{label}' has reached its usage limit.";
                                            result.AddErrorMessage(reason);
                                            return (null, [], []);
                                        }

                                        // Atomically mark bulk coupon code redeemed inside the same DB transaction
                                        Guid? redeemedCouponCodeId = null;
                                        if (discount.IsBulkCodePool)
                                        {
                                            var appliedPoolCode = preparedOrders
                                                .SelectMany(o => o.LineItems ?? [])
                                                .Where(li => li.LineItemType == LineItemType.Discount &&
                                                             li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var dIdObj) &&
                                                             Guid.TryParse(dIdObj.UnwrapJsonElement()?.ToString(), out var parsedDiscountId) &&
                                                             parsedDiscountId == discountId &&
                                                             li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out _))
                                                .Select(li => li.ExtendedData[Constants.ExtendedDataKeys.DiscountCode].UnwrapJsonElement()?.ToString()?.Trim().ToUpperInvariant())
                                                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

                                            var isMasterCode = !string.IsNullOrWhiteSpace(discount.Code) &&
                                                string.Equals(appliedPoolCode, discount.Code.Trim(), StringComparison.OrdinalIgnoreCase);

                                            if (!string.IsNullOrWhiteSpace(appliedPoolCode) && !isMasterCode)
                                            {
                                                var nowUtc = DateTime.UtcNow;
                                                redeemedCouponCodeId = await db.DiscountCouponCodes
                                                    .AsNoTracking()
                                                    .Where(c => c.DiscountId == discountId &&
                                                                c.Code == appliedPoolCode &&
                                                                !c.IsRevoked &&
                                                                c.RedemptionCount < c.MaxRedemptions &&
                                                                (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc))
                                                    .Select(c => (Guid?)c.Id)
                                                    .FirstOrDefaultAsync(cancellationToken);

                                                if (!redeemedCouponCodeId.HasValue)
                                                {
                                                    result.AddErrorMessage($"Coupon code '{appliedPoolCode}' is no longer valid or has already been redeemed.");
                                                    return (null, [], []);
                                                }

                                                var redeemedRows = await db.DiscountCouponCodes
                                                    .Where(c => c.Id == redeemedCouponCodeId.Value &&
                                                                !c.IsRevoked &&
                                                                c.RedemptionCount < c.MaxRedemptions &&
                                                                (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc))
                                                    .ExecuteUpdateAsync(setters => setters
                                                        .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount + 1)
                                                        .SetProperty(c => c.RedeemedByCustomerId, preparedInvoice.CustomerId)
                                                        .SetProperty(c => c.RedeemedInvoiceId, preparedInvoice.Id)
                                                        .SetProperty(c => c.RedeemedAtUtc, nowUtc), cancellationToken);

                                                if (redeemedRows != 1)
                                                {
                                                    result.AddErrorMessage($"Coupon code '{appliedPoolCode}' is no longer valid or has already been redeemed.");
                                                    return (null, [], []);
                                                }

                                                var stagedUsage = db.DiscountUsages.Local.FirstOrDefault(
                                                    u => u.DiscountId == discountId && u.InvoiceId == preparedInvoice.Id);
                                                if (stagedUsage != null)
                                                {
                                                    stagedUsage.DiscountCouponCodeId = redeemedCouponCodeId.Value;
                                                }
                                            }
                                        }
                                    }

                                    // Ensure any orders modified or added by notification handlers inherit invoice.StoreId
                                    preparedInvoice.StoreId ??= stampStoreId;
                                    foreach (var o in preparedOrders)
                                    {
                                        o.StoreId ??= preparedInvoice.StoreId;
                                    }

                                    // Save invoice, orders, superseded cancellations, and discount usage atomically.
                                    db.Invoices.Add(preparedInvoice);
                                    await db.SaveChangesAsync(cancellationToken);

                                    // Cross-node atomic CAS claim of DraftOrder.ConvertedInvoiceId inside the same transaction
                                    // guarantees at most one active non-cancelled checkout invoice can exist for a DraftOrder.
                                    if (linkedDraftOrderId.HasValue && draftOrderService != null)
                                    {
                                        var claimedDraftRows = await db.DraftOrders
                                            .Where(d => d.Id == linkedDraftOrderId.Value &&
                                                        (d.Status == DraftOrderStatus.Open || d.Status == DraftOrderStatus.LinkSent) &&
                                                        d.ConvertedInvoiceId == expectedPriorDraftInvoiceId)
                                            .ExecuteUpdateAsync(s => s
                                                .SetProperty(d => d.ConvertedInvoiceId, preparedInvoice.Id)
                                                .SetProperty(d => d.DateUpdated, DateTime.UtcNow), cancellationToken);

                                        if (claimedDraftRows == 0)
                                        {
                                            result.AddErrorMessage("This draft order is already being checked out or has been completed. Please refresh and try again.");
                                            return (null, [], []);
                                        }

                                        // The claim locks the draft, so staff on another server cannot change it any more. They can have since it was read.
                                        var claimedDraft = await db.DraftOrders.AsNoTracking().Include(d => d.LineItems)
                                            .FirstAsync(d => d.Id == linkedDraftOrderId.Value, cancellationToken);
                                        if (!DraftOrderQuoteFingerprint.BasketMatchesDraftQuote(basket, claimedDraft))
                                        {
                                            result.AddErrorMessage(QuoteAvailability.ChangedMessage);
                                            return (null, [], []);
                                        }

                                        endedDraftHold = await DraftOrderHold.EndAsync(db, claimedDraft, cancellationToken);
                                    }

                                    if (supersededIds.Count > 0)
                                    {
                                        logger.LogInformation(
                                            "Superseded {Count} previous unpaid invoice(s) for basket {BasketId} when creating invoice {InvoiceId}",
                                            supersededIds.Count,
                                            preparedInvoice.BasketId,
                                            preparedInvoice.Id);
                                    }

                                    logger.LogInformation("Created invoice {InvoiceId} with {OrderCount} orders from {GroupCount} warehouse groups",
                                        preparedInvoice.Id, preparedOrders.Count, shippingResult.WarehouseGroups.Count);

                                    return (preparedInvoice, preparedOrders, pendingReleases);
                                });

                            if (createdInvoice == null)
                            {
                                // Explicit business/validation failure — do NOT complete scope or retry
                                break;
                            }

                            scope.Complete();
                            invoice = createdInvoice;
                            orders = createdOrders;
                            supersededStockReleases = pendingSupersededReleases;
                            scopeCommitted = true;
                            break;
                        }
                        catch (DbUpdateException ex) when (IsInvoiceNumberUniqueViolation(ex))
                        {
                            logger.LogWarning(
                                ex,
                                "InvoiceNumber unique constraint collision for prefix '{Prefix}' (attempt {Attempt}/{MaxAttempts}). Retrying on a fresh scope.",
                                invoiceNumberPrefix,
                                attempt + 1,
                                MaxInvoiceNumberRetryAttempts);
                            hasOwnNumber = false;

                            if (attempt == MaxInvoiceNumberRetryAttempts - 1)
                            {
                                result.AddErrorMessage("Unable to generate a unique invoice number due to concurrent updates. Please try again.");
                                break;
                            }
                        }
                        catch (Exception ex) when (!scopeCommitted && (ex is DbUpdateConcurrencyException || TransientDatabaseRetry.IsSqlServerDeadlock(ex)))
                        {
                            // Staff, or the job for unpaid orders, changed the draft or an earlier invoice of this basket. Nothing was saved.
                            logger.LogWarning(
                                ex,
                                "Creating the invoice of basket {BasketId} lost to another write (attempt {Attempt}/{MaxAttempts}). Retrying on a fresh scope.",
                                basket.Id,
                                attempt + 1,
                                MaxInvoiceNumberRetryAttempts);
                            lostToAnotherWrite = true;

                            if (attempt == MaxInvoiceNumberRetryAttempts - 1)
                            {
                                result.AddErrorMessage("Your order was changed at the same moment. Please try again.");
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    invoiceNumberLock.Release();
                }
            }

            async Task<bool> PublishSavingAsync()
            {
                // Publish InvoiceSavingNotification - handlers can validate/modify or cancel
                var invoiceSavingNotification = new InvoiceSavingNotification(preparedInvoice);
                if (await notificationPublisher.PublishCancelableAsync(invoiceSavingNotification, cancellationToken))
                {
                    result.AddErrorMessage($"Invoice creation cancelled: {invoiceSavingNotification.CancelReason ?? "Cancelled by handler"}");
                    return false;
                }

                // Publish OrderCreatingNotification for each order - handlers can validate/modify or cancel
                foreach (var order in preparedOrders)
                {
                    var orderCreatingNotification = new OrderCreatingNotification(order);
                    if (await notificationPublisher.PublishCancelableAsync(orderCreatingNotification, cancellationToken))
                    {
                        result.AddErrorMessage($"Order creation cancelled for warehouse {order.WarehouseId}: {orderCreatingNotification.CancelReason ?? "Cancelled by handler"}");
                        return false;
                    }
                }

                foreach (var order in preparedOrders)
                {
                    var hasBackorderedItem = order.LineItems?.Any(li =>
                        li.LineItemType == LineItemType.Product &&
                        li.ProductId.HasValue &&
                        backorderedStockKeys.Contains((li.ProductId.Value, order.WarehouseId))) == true;

                    order.Status = hasBackorderedItem
                        ? OrderStatus.AwaitingStock
                        : OrderStatus.ReadyToFulfill;
                }

                // Publish OrderSavingNotification for each order before superseding or persisting
                foreach (var order in preparedOrders)
                {
                    var orderSavingNotification = new OrderSavingNotification(order);
                    if (await notificationPublisher.PublishCancelableAsync(orderSavingNotification, cancellationToken))
                    {
                        result.AddErrorMessage($"Order save cancelled for warehouse {order.WarehouseId}: {orderSavingNotification.CancelReason ?? "Cancelled by handler"}");
                        return false;
                    }
                }

                return true;
            }
        }
        catch
        {
            if (!scopeCommitted)
            {
                await ReleaseReservedStockCompensatingAsync(reservedStockItems, "checkout invoice creation exception");
            }
            throw;
        }

        if (!scopeCommitted || invoice == null)
        {
            await ReleaseReservedStockCompensatingAsync(reservedStockItems, "checkout invoice creation failure");

            if (result.Messages.Count == 0)
            {
                result.AddErrorMessage("Invoice creation pipeline returned no invoice.");
            }

            return result;
        }

        // Release stock reservations for superseded unpaid invoices strictly AFTER scope commit & disposal.
        // The superseded invoices are already committed as cancelled (the expiry job skips them), so this must
        // never observe the request token or prevent the committed invoice from being returned.
        await ReleaseStockItemsOutsideScopeAsync(supersededStockReleases, "superseded unpaid invoice", CancellationToken.None);
        await ReleaseStockItemsOutsideScopeAsync(
            endedDraftHold.ConvertAll(hold => new StockReleaseItem(hold.ProductId, hold.WarehouseId, hold.Quantity, Guid.Empty, Guid.Empty)),
            $"hold of the draft order {linkedDraftOrderId}",
            CancellationToken.None);
        await OrderStatusChangePublisher.PublishAllAsync(
            notificationPublisher, supersededOrders, OrderStatusChangeSource.Superseded, logger);

        // Publish post-persistence notifications AFTER scope completion
        // This ensures handlers get their own clean DbContext without nesting issues
        // Wrapped in try-catch: invoice is already committed, notification failures must not
        // prevent the invoice from being returned to the caller
        // When suppressNotifications is true (checkout pre-payment), defer notifications until
        // payment is confirmed via PublishDeferredInvoiceNotificationsAsync
        if (!suppressNotifications)
        {
            try
            {
                await notificationPublisher.PublishAsync(new InvoiceSavedNotification(invoice), cancellationToken);

                foreach (var order in orders)
                {
                    await notificationPublisher.PublishAsync(new OrderCreatedNotification(order), cancellationToken);
                }

                // Publish OrderSavedNotification for each order
                foreach (var order in orders)
                {
                    await notificationPublisher.PublishAsync(new OrderSavedNotification(order), cancellationToken);
                }

                // Publish aggregate notification for the entire checkout operation
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        invoice,
                        AggregateChangeType.Created,
                        AggregateChangeSource.Invoice,
                        invoice),
                    cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing post-save notifications for invoice {InvoiceId}. Invoice was saved successfully.",
                    invoice.Id);
            }
        }
        else
        {
            logger.LogInformation(
                "Notifications suppressed for invoice {InvoiceId} (checkout pre-payment). Will be published after payment confirmation.",
                invoice.Id);
        }

        // Note: Abandoned checkout conversion is now handled on successful payment
        // via AbandonedCheckoutConversionHandler (PaymentCreatedNotification).
        // We intentionally do not mark conversion at invoice creation time.

        result.ResultObject = invoice;
        return result;
    }

    private decimal? CalculateShippingCost(
        ShippingOption shippingOption,
        Merchello.Core.Locality.Models.Address shippingAddress,
        string storeCurrency,
        decimal? totalWeightKg = null,
        decimal? orderSubTotal = null,
        decimal? orderTax = null,
        int? totalQuantity = null)
    {
        var countryCode = shippingAddress.CountryCode;
        if (string.IsNullOrEmpty(countryCode))
        {
            logger.LogWarning("No country code provided for shipping cost calculation for option {OptionId}",
                shippingOption.Id);
            return null;
        }

        var regionCode = shippingAddress.CountyState?.RegionCode;
        var cost = shippingCostResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = shippingOption,
            CountryCode = countryCode,
            RegionCode = regionCode,
            WeightKg = totalWeightKg,
            PostalCode = shippingAddress.PostalCode,
            OrderSubTotal = orderSubTotal,
            OrderTax = orderTax,
            ItemQuantity = totalQuantity,
            CurrencyCode = storeCurrency
        });

        if (!cost.HasValue)
        {
            logger.LogWarning("No shipping cost configured or destination/postcode blocked for option {OptionId} to {Country}/{State}/{Postal}",
                shippingOption.Id, countryCode, regionCode, shippingAddress.PostalCode);
            return null;
        }

        var finalCost = Math.Max(0m, cost.Value);

        // Apply per-warehouse flat-rate exclusions and markup consistently with DefaultOrderGroupingStrategy
        if (string.Equals(shippingOption.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase) &&
            shippingOption.Warehouse != null)
        {
            var flatRateConfig = shippingOption.Warehouse.ProviderConfigs
                .FirstOrDefault(c => string.Equals(c.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase));

            if (flatRateConfig != null)
            {
                var serviceCode = $"flat-{shippingOption.Id}";
                if (!flatRateConfig.IsEnabled || flatRateConfig.IsServiceExcluded(serviceCode))
                {
                    return null;
                }

                var markup = flatRateConfig.GetMarkupForService(serviceCode);
                if (markup != 0m)
                {
                    finalCost = currencyService.Round(Math.Max(0m, finalCost * (1m + (markup / 100m))), storeCurrency);
                }
            }
        }

        return finalCost;
    }

    private static decimal GetDecimalFromExtendedData(Dictionary<string, object> extendedData, string key) =>
        extendedData.GetValueOrDefault(key).ToDecimalOrZero();

    private LineItem CreateOrderDiscountLineItem(
        LineItem discountLineItem,
        LineItem? linkedOrderLineItem,
        decimal orderSubTotal,
        int allocatedQuantity,
        int originalQuantity,
        ExchangeRateQuote? pricingQuote,
        string presentmentCurrency)
    {
        var discountTypeStr = discountLineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj)
            ? typeObj.UnwrapJsonElement()?.ToString()
            : null;

        if (string.Equals(discountTypeStr, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase))
        {
            var percentageValue = GetDecimalFromExtendedData(discountLineItem.ExtendedData, Constants.ExtendedDataKeys.DiscountValue);
            if (percentageValue <= 0m)
            {
                percentageValue = Math.Abs(discountLineItem.Amount);
            }

            var baseTotal = linkedOrderLineItem != null
                ? currencyService.Round(linkedOrderLineItem.Amount * linkedOrderLineItem.Quantity, presentmentCurrency)
                : orderSubTotal;
            var calculatedDiscount = -currencyService.Round(baseTotal * (percentageValue / 100m), presentmentCurrency);

            return lineItemFactory.CreateDiscountForOrder(
                discountLineItem,
                allocatedQuantity: 1,
                originalQuantity: 1,
                calculatedDiscount,
                presentmentCurrency);
        }

        if (string.Equals(discountTypeStr, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase))
        {
            var baseTotal = linkedOrderLineItem != null
                ? currencyService.Round(linkedOrderLineItem.Amount * linkedOrderLineItem.Quantity, presentmentCurrency)
                : orderSubTotal;

            return lineItemFactory.CreateDiscountForOrder(
                discountLineItem,
                allocatedQuantity: 1,
                originalQuantity: 1,
                -baseTotal,
                presentmentCurrency);
        }

        return lineItemFactory.CreateDiscountForOrder(
            discountLineItem,
            allocatedQuantity,
            originalQuantity,
            ConvertToPresentmentCurrency(discountLineItem.Amount, pricingQuote, presentmentCurrency),
            presentmentCurrency);
    }

    private decimal CalculateExpectedFullLineDiscountAmount(
        LineItem discountLineItem,
        decimal unitAmountInPresentmentCurrency,
        int fullQuantity,
        ExchangeRateQuote? pricingQuote,
        string presentmentCurrency)
    {
        var discountTypeStr = discountLineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj)
            ? typeObj.UnwrapJsonElement()?.ToString()
            : null;

        if (string.Equals(discountTypeStr, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase))
        {
            var percentageValue = GetDecimalFromExtendedData(discountLineItem.ExtendedData, Constants.ExtendedDataKeys.DiscountValue);
            if (percentageValue <= 0m)
            {
                percentageValue = Math.Abs(discountLineItem.Amount);
            }

            var fullBaseTotal = currencyService.Round(unitAmountInPresentmentCurrency * fullQuantity, presentmentCurrency);
            return -currencyService.Round(fullBaseTotal * (percentageValue / 100m), presentmentCurrency);
        }

        if (string.Equals(discountTypeStr, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase))
        {
            return -currencyService.Round(unitAmountInPresentmentCurrency * fullQuantity, presentmentCurrency);
        }

        return currencyService.Round(
            ConvertToPresentmentCurrency(discountLineItem.Amount, pricingQuote, presentmentCurrency),
            presentmentCurrency);
    }

    private static (decimal? CostInStoreCurrency, DateTime? QuotedAt) ResolveGroupShippingCostInStoreCurrency(
        WarehouseShippingGroup group,
        string selectionKey,
        CheckoutSession checkoutSession,
        string basketFingerprint)
    {
        if (string.IsNullOrWhiteSpace(selectionKey))
        {
            return (null, null);
        }

        var matchedOption = group.AvailableShippingOptions
            .FirstOrDefault(o => string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));
        var hasValidQuote = checkoutSession.QuotedShippingCosts.TryGetValue(group.GroupId, out var quotedCost) &&
                            quotedCost.IsValidFor(selectionKey, basketFingerprint);

        // Honor the lower of the quoted and the current price, of a carrier and of the store itself, matching
        // CheckoutService.SaveShippingSelectionsAsync: the shopper pays what the checkout showed. A carrier that does not
        // answer right now has still quoted its price; an option of the store that is gone cannot be ordered.
        if (matchedOption == null)
        {
            return hasValidQuote && Shipping.Extensions.SelectionKeyExtensions.IsDynamicProvider(selectionKey)
                ? (Math.Max(0m, quotedCost!.Cost), quotedCost.QuotedAt)
                : (null, null);
        }

        return hasValidQuote && quotedCost!.Cost <= matchedOption.Cost
            ? (Math.Max(0m, quotedCost.Cost), quotedCost.QuotedAt)
            : (Math.Max(0m, matchedOption.Cost), DateTime.UtcNow);
    }

    private static void SyncPromotionalFixedDiscountMetadata(LineItem discountLineItem)
    {
        if (discountLineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj) &&
            string.Equals(typeObj.UnwrapJsonElement()?.ToString(), nameof(DiscountValueType.FixedAmount), StringComparison.OrdinalIgnoreCase))
        {
            discountLineItem.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] =
                Math.Abs(discountLineItem.Amount).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <inheritdoc />
    public async Task<Dictionary<(Guid ProductId, Guid WarehouseId), int>> GetReleasableUnpaidInvoiceReservationsAsync(
        Guid basketId,
        CancellationToken cancellationToken = default)
    {
        if (basketId == Guid.Empty)
        {
            return new Dictionary<(Guid ProductId, Guid WarehouseId), int>();
        }

        Guid? linkedDraftOrderId = null;
        using (var basketScope = efCoreScopeProvider.CreateScope())
        {
            var protectedJson = await basketScope.ExecuteWithContextAsync(async db =>
                await db.Baskets
                    .AsNoTracking()
                    .Where(b => b.Id == basketId)
                    .Select(b => b.ProtectedExtendedDataJson)
                    .FirstOrDefaultAsync(cancellationToken));
            basketScope.Complete();

            if (!string.IsNullOrWhiteSpace(protectedJson))
            {
                try
                {
                    var protectedData = JsonSerializer.Deserialize<Dictionary<string, string>>(protectedJson);
                    if (protectedData != null)
                    {
                        var draftEntry = protectedData.FirstOrDefault(kvp =>
                            string.Equals(kvp.Key, Constants.ExtendedDataKeys.DraftOrderId, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(draftEntry.Value) &&
                            Guid.TryParse(draftEntry.Value, out var parsedDraftId) &&
                            parsedDraftId != Guid.Empty)
                        {
                            linkedDraftOrderId = parsedDraftId;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed JSON; proceed without draft-hold offset
                }
            }
        }

        return await GetReleasableUnpaidInvoiceReservationsCoreAsync(
            basketId,
            linkedDraftOrderId,
            priorDraftInvoiceId: null,
            cancellationToken);
    }

    private async Task<Dictionary<(Guid ProductId, Guid WarehouseId), int>> GetReleasableUnpaidInvoiceReservationsCoreAsync(
        Guid basketId,
        Guid? linkedDraftOrderId,
        Guid? priorDraftInvoiceId,
        CancellationToken cancellationToken)
    {
        var releasable = new Dictionary<(Guid ProductId, Guid WarehouseId), int>();
        if (basketId == Guid.Empty && !linkedDraftOrderId.HasValue && !priorDraftInvoiceId.HasValue)
        {
            return releasable;
        }

        DraftOrder? activeDraftHold = null;
        List<Invoice> staleInvoices = [];

        // On SQL Server this can lose a deadlock to staff who save or delete the draft at the same moment
        await TransientDatabaseRetry.ExecuteAsync(
            ReadAsync, logger, $"Reading the reservations of basket {basketId}", cancellationToken, retriesSqliteLocks: false);

        async Task ReadAsync()
        {
            var effectivePriorDraftInvoiceId = priorDraftInvoiceId;
            using var scope = efCoreScopeProvider.CreateScope();
            (activeDraftHold, staleInvoices) = await scope.ExecuteWithContextAsync(async db =>
            {
                DraftOrder? draft = null;
                if (linkedDraftOrderId.HasValue)
                {
                    draft = await db.DraftOrders
                        .AsNoTracking()
                        .Include(d => d.LineItems)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(d => d.Id == linkedDraftOrderId.Value, cancellationToken);

                    if (!effectivePriorDraftInvoiceId.HasValue &&
                        draft?.ConvertedInvoiceId is Guid convertedId &&
                        convertedId != Guid.Empty)
                    {
                        effectivePriorDraftInvoiceId = convertedId;
                    }
                }

                List<Invoice> invoices = [];
                if (basketId != Guid.Empty || effectivePriorDraftInvoiceId.HasValue)
                {
                    invoices = await db.Invoices
                        .AsNoTracking()
                        .Include(i => i.Payments)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.Shipments)
                        .AsSplitQuery()
                        .Where(i => !i.IsDeleted &&
                                    !i.IsCancelled &&
                                    ((basketId != Guid.Empty && i.BasketId == basketId) ||
                                     (effectivePriorDraftInvoiceId.HasValue && i.Id == effectivePriorDraftInvoiceId.Value)))
                        .ToListAsync(cancellationToken);
                }

                return (draft, invoices);
            });
            scope.Complete();
        }

        // Include active temporary inventory hold owned by the linked DraftOrder so scarce stock
        // reserved specifically for this quote never self-deadlocks warehouse selection or validation.
        if (activeDraftHold is { ReserveInventory: true } &&
            activeDraftHold.Status is DraftOrderStatus.Open or DraftOrderStatus.LinkSent &&
            (!activeDraftHold.ReserveInventoryUntilUtc.HasValue || activeDraftHold.ReserveInventoryUntilUtc.Value > DateTime.UtcNow))
        {
            var draftPhysicalHolds = activeDraftHold.LineItems
                .Where(li => li.ProductId.HasValue && li.WarehouseId.HasValue && li.Quantity > 0)
                .Select(li => (ProductId: li.ProductId!.Value, WarehouseId: li.WarehouseId!.Value, li.Quantity))
                .ToList();

            if (draftPhysicalHolds.Count > 0)
            {
                var distinctDraftProductIds = draftPhysicalHolds.Select(x => x.ProductId).Distinct().ToList();
                var explodedBundlesByProduct = await ResolveExplodedBundleLeafQuantitiesAsync(distinctDraftProductIds, cancellationToken);

                foreach (var (productId, warehouseId, quantity) in draftPhysicalHolds)
                {
                    if (explodedBundlesByProduct.TryGetValue(productId, out var leafMap) && leafMap.Count > 0)
                    {
                        foreach (var (leafProductId, qtyPerBundle) in leafMap)
                        {
                            var leafKey = (leafProductId, warehouseId);
                            releasable[leafKey] = releasable.GetValueOrDefault(leafKey) + (quantity * qtyPerBundle);
                        }
                    }
                    else
                    {
                        var key = (productId, warehouseId);
                        releasable[key] = releasable.GetValueOrDefault(key) + quantity;
                    }
                }
            }
        }

        foreach (var staleInvoice in staleInvoices)
        {
            if (HasSuccessfulPayment(staleInvoice.Payments))
            {
                continue;
            }

            var activeOrders = (staleInvoice.Orders ?? [])
                .Where(o => o.Status != OrderStatus.Cancelled)
                .ToList();

            if (activeOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
            {
                continue;
            }

            var allCanCancel = true;
            foreach (var order in activeOrders)
            {
                if (!await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken))
                {
                    allCanCancel = false;
                    break;
                }
            }

            if (!allCanCancel)
            {
                continue;
            }

            var rawPhysicalReservations = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
            foreach (var order in activeOrders)
            {
                foreach (var (lineItem, unallocatedQuantity) in GetUnallocatedPhysicalLineItems(order))
                {
                    rawPhysicalReservations.Add((lineItem.ProductId!.Value, order.WarehouseId, unallocatedQuantity));
                }
            }

            if (rawPhysicalReservations.Count > 0)
            {
                var distinctProductIds = rawPhysicalReservations.Select(x => x.ProductId).Distinct().ToList();
                var explodedBundlesByProduct = await ResolveExplodedBundleLeafQuantitiesAsync(distinctProductIds, cancellationToken);

                foreach (var (productId, warehouseId, unallocatedQuantity) in rawPhysicalReservations)
                {
                    if (explodedBundlesByProduct.TryGetValue(productId, out var leafMap) && leafMap.Count > 0)
                    {
                        foreach (var (leafProductId, qtyPerBundle) in leafMap)
                        {
                            var leafKey = (leafProductId, warehouseId);
                            releasable[leafKey] = releasable.GetValueOrDefault(leafKey) + (unallocatedQuantity * qtyPerBundle);
                        }
                    }
                    else
                    {
                        var key = (productId, warehouseId);
                        releasable[key] = releasable.GetValueOrDefault(key) + unallocatedQuantity;
                    }
                }
            }
        }

        return releasable;
    }

    private async Task<Dictionary<Guid, Dictionary<Guid, int>>> ResolveExplodedBundleLeafQuantitiesAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, Dictionary<Guid, int>>();
        if (productIds.Count == 0)
        {
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var bundleRootIds = await db.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id) &&
                            p.IsBundle &&
                            p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                .Select(p => p.Id)
                .ToListAsync(ct);

            foreach (var rootId in bundleRootIds)
            {
                var leafTotals = new Dictionary<Guid, int>();
                var queue = new Queue<(Guid ProductId, int Multiplier, HashSet<Guid> Path)>();
                queue.Enqueue((rootId, 1, [rootId]));
                var visited = 0;

                while (queue.Count > 0 && visited < 256)
                {
                    visited++;
                    var (currentId, mult, path) = queue.Dequeue();
                    var children = await db.ProductBundleComponents
                        .AsNoTracking()
                        .Include(c => c.ComponentProduct)
                        .Where(c => c.BundleProductId == currentId && !c.IsOptional)
                        .ToListAsync(ct);

                    foreach (var child in children)
                    {
                        var nextQty = Math.Max(1, child.Quantity) * mult;
                        if (child.ComponentProduct is { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                            !path.Contains(child.ComponentProductId))
                        {
                            var nextPath = new HashSet<Guid>(path) { child.ComponentProductId };
                            queue.Enqueue((child.ComponentProductId, nextQty, nextPath));
                        }
                        else
                        {
                            leafTotals[child.ComponentProductId] = leafTotals.GetValueOrDefault(child.ComponentProductId) + nextQty;
                        }
                    }
                }

                if (leafTotals.Count > 0)
                {
                    result[rootId] = leafTotals;
                }
            }

            return true;
        });
        scope.Complete();
        return result;
    }

    private Task<string> GenerateNextInvoiceNumberAsync(
        MerchelloDbContext db,
        string invoiceNumberPrefix,
        string? invoiceNumberTemplate,
        CancellationToken cancellationToken)
    {
        var generator = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();
        var context = new InvoiceNumberGenerationContext
        {
            Prefix = invoiceNumberPrefix,
            Template = invoiceNumberTemplate,
            StoreKey = storeContext?.CurrentStoreKey ?? Constants.MultiStore.DefaultStoreKey,
            UtcNow = DateTime.UtcNow
        };

        return generator.GenerateNextAsync(db, context, cancellationToken);
    }

    /// <summary>
    /// The number that a new invoice will most likely get, for handlers that run before it is saved.
    /// </summary>
    private Task<string> GetExpectedInvoiceNumberAsync(string prefix, string? template, CancellationToken cancellationToken) =>
        TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                // Never completed: a generator that counts in the database must not use up a number here
                using var scope = efCoreScopeProvider.CreateScope();
                return await scope.ExecuteWriteWithContextAsync(
                    db => GenerateNextInvoiceNumberAsync(db, prefix, template, cancellationToken));
            },
            logger,
            "Reading the next invoice number",
            cancellationToken,
            retriesSqliteLocks: false);

    /// <summary>
    /// Reads in a scope of its own, and again after a deadlock.
    /// </summary>
    private Task<T> ReadAsync<T>(Func<MerchelloDbContext, Task<T>> read, string operationName, CancellationToken cancellationToken) =>
        TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var value = await scope.ExecuteWithContextAsync(read);
                scope.Complete();
                return value;
            },
            logger,
            operationName,
            cancellationToken,
            retriesSqliteLocks: false);

    private static bool IsInvoiceNumberUniqueViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var isUniqueError =
            message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("2601", StringComparison.Ordinal) ||
            message.Contains("2627", StringComparison.Ordinal);

        return isUniqueError &&
               message.Contains("InvoiceNumber", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the shipping selection key for a warehouse group, with auto-select fallback
    /// to the cheapest available option when the session selection is missing or invalid.
    /// </summary>
    private string ResolveShippingSelectionKey(WarehouseShippingGroup group, CheckoutSession checkoutSession)
    {
        // First check if the strategy already resolved the selection (POST-SELECTION flow)
        var selectionKey = group.SelectedShippingOptionId ?? string.Empty;

        // Fall back to lookup from checkout session if not set
        if (string.IsNullOrEmpty(selectionKey) &&
            checkoutSession.SelectedShippingOptions.TryGetValue(group.GroupId, out var groupSelection))
        {
            selectionKey = groupSelection;
        }
        if (string.IsNullOrEmpty(selectionKey) &&
            checkoutSession.SelectedShippingOptions.TryGetValue(group.WarehouseId, out var warehouseSelection))
        {
            selectionKey = warehouseSelection;
        }

        // If we have a valid selection key, return it
        if (!string.IsNullOrEmpty(selectionKey) &&
            (Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(selectionKey, out _) ||
             Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out _, out _, out _)))
        {
            return selectionKey;
        }

        // Auto-select cheapest shipping as fallback (handles sessions with no shipping selected yet)
        var autoSelected = group.AvailableShippingOptions
            .OrderBy(o => o.Cost)
            .ThenBy(Checkout.Services.ShippingAutoSelector.GetEffectiveDeliveryDays)
            .Select(o => o.SelectionKey)
            .FirstOrDefault();

        if (autoSelected != null &&
            (Shipping.Extensions.SelectionKeyExtensions.TryParseLocalPickup(autoSelected, out _) ||
             Shipping.Extensions.SelectionKeyExtensions.TryParse(autoSelected, out _, out _, out _)))
        {
            logger.LogInformation(
                "Auto-selected shipping {SelectionKey} for warehouse group {GroupId} (Warehouse: {WarehouseId}) - original selection was missing or invalid",
                autoSelected, group.GroupId, group.WarehouseId);
            return autoSelected;
        }

        // No valid options available - return empty (caller must handle)
        return string.Empty;
    }

    private static bool BasketRequiresShipping(Basket basket)
    {
        return basket.LineItems.Any(li =>
            li.LineItemType == LineItemType.Product && !IsDigitalLineItem(li));
    }

    private static bool IsDigitalLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue("IsDigital", out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private static bool IsSubscriptionLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private static Dictionary<Guid, decimal> CollectDiscountAmounts(IReadOnlyCollection<Order> orders)
    {
        var discountAmounts = new Dictionary<Guid, decimal>();
        foreach (var lineItem in orders
                     .SelectMany(o => o.LineItems ?? [])
                     .Where(li => li.LineItemType == LineItemType.Discount))
        {
            var discountId = TryGetDiscountId(lineItem);
            if (!discountId.HasValue)
            {
                continue;
            }

            var amount = Math.Abs((lineItem.AmountInStoreCurrency ?? lineItem.Amount) * lineItem.Quantity);
            if (amount <= 0)
            {
                continue;
            }

            discountAmounts.TryAdd(discountId.Value, 0m);
            discountAmounts[discountId.Value] += amount;
        }

        return discountAmounts;
    }

    private static Guid? TryGetDiscountId(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var value) || value == null)
        {
            return null;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            Guid guid => guid,
            string s when Guid.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    public async Task<CrudResult<bool>> UpdateOrderStatusAsync(
        UpdateOrderStatusParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        // Resolve owning invoice ID in a short read-only scope so we can serialize via per-invoice lock.
        var invoiceIdForLock = await ReadAsync(
            db => db.Orders
                .AsNoTracking()
                .Where(o => o.Id == parameters.OrderId)
                .Select(o => (Guid?)o.InvoiceId)
                .FirstOrDefaultAsync(cancellationToken),
            $"Reading order {parameters.OrderId}",
            cancellationToken);

        if (!invoiceIdForLock.HasValue)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Order {parameters.OrderId} not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        Order? updatedOrder = null;
        OrderStatus? previousStatus = null;
        var saved = false;

        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceIdForLock.Value, async () =>
        {
            // Phase 1: Read-only pre-check so cancelable notifications never execute inside an open write EFCoreScope.
            var precheckOrder = await ReadAsync(
                async db =>
                {
                    var order = await db.Orders
                        .AsNoTracking()
                        .Include(o => o.LineItems)
                        .Include(o => o.Shipments)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, cancellationToken);
                    if (order != null)
                    {
                        // Read separately: joined to the order it can deadlock with an invoice edit on SQL Server.
                        order.Invoice = await db.Invoices
                            .AsNoTracking()
                            .FirstOrDefaultAsync(i => i.Id == order.InvoiceId, cancellationToken);
                    }

                    return order;
                },
                $"Reading order {parameters.OrderId}",
                cancellationToken);

            if (precheckOrder == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Order {parameters.OrderId} not found",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            if (parameters.ExpectedCurrentStatus.HasValue && precheckOrder.Status != parameters.ExpectedCurrentStatus.Value)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Order status changed concurrently (expected {parameters.ExpectedCurrentStatus.Value}, actual {precheckOrder.Status})",
                    ResultMessageType = ResultMessageType.Warning
                });
                return;
            }

            var precheckCanTransition = await statusHandler.CanTransitionAsync(precheckOrder, parameters.NewStatus, cancellationToken);
            if (!precheckCanTransition)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Cannot transition order from {precheckOrder.Status} to {parameters.NewStatus}",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            await EnsureStoreSettingsReadableAsync(precheckOrder.Invoice?.StoreId, cancellationToken);

            var changingNotification = new OrderStatusChangingNotification(
                precheckOrder,
                precheckOrder.Status,
                parameters.NewStatus,
                parameters.Reason);
            if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = changingNotification.CancelReason ?? "Operation cancelled",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            // An order only goes on with items that are reserved for it.
            var needsOwnStock = parameters.NewStatus is not (OrderStatus.OnHold or OrderStatus.AwaitingStock or OrderStatus.Cancelled);
            if (needsOwnStock && UnreservedStock.Has(precheckOrder))
            {
                await new OrderStockReserver(efCoreScopeProvider, notificationPublisher, logger)
                    .TryReserveAsync(parameters.OrderId, cancellationToken);
            }

            List<StockReleaseItem> pendingStockReleases = [];
            List<StockReversalItem> pendingStockReversals = [];

            IReadOnlyList<OrderGood> leaving = [];

            // Phase 2: Short write scope with atomic conditional SQL claim for cancellation transitions.
            await TransientDatabaseRetry.ExecuteAsync(
                SaveAsync, logger, $"Changing the status of order {parameters.OrderId}", cancellationToken, retriesSqliteLocks: false);

            async Task SaveAsync()
            {
                // A deadlock has undone everything that the try before it did
                pendingStockReleases.Clear();
                pendingStockReversals.Clear();
                leaving = [];
                saved = false;
                updatedOrder = null;
                previousStatus = null;
                result.ResultObject = false;
                using var scope = efCoreScopeProvider.CreateScope();
                saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireAsync(
                        db, parameters.OrderId, cancellationToken, changesOrderFirst: parameters.NewStatus == OrderStatus.Cancelled);

                    var order = await OwnOrderRows.LoadOrderAsync(db, parameters.OrderId, cancellationToken);

                    if (order == null)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Order {parameters.OrderId} not found",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    if (parameters.ExpectedCurrentStatus.HasValue && order.Status != parameters.ExpectedCurrentStatus.Value)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Order status changed concurrently (expected {parameters.ExpectedCurrentStatus.Value}, actual {order.Status})",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        return false;
                    }

                    var canTransition = await statusHandler.CanTransitionAsync(order, parameters.NewStatus, cancellationToken);
                    if (!canTransition)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Cannot transition order from {order.Status} to {parameters.NewStatus}",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    var oldStatus = order.Status;

                    if (oldStatus == OrderStatus.OnHold &&
                        !await OrderHoldState.CanReleaseAsync(db, order, parameters.RequestedBy, cancellationToken))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "The order is on hold for another reason",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        return false;
                    }

                    if (parameters.IsStillWanted is { } isStillWanted && !await isStillWanted(db, order, cancellationToken))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "The hold on this order changed",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        return false;
                    }

                    if (needsOwnStock && UnreservedStock.Has(order))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Not all items of this order are reserved for it, and there is not enough free stock. Add stock or edit the order.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    if (StatusStock.LetsGoodsLeave(oldStatus, parameters.NewStatus))
                    {
                        (leaving, var shortOf) = await StatusStock.CheckAsync(
                            db, order, await StatusStock.RecordAsync(db, order, cancellationToken), cancellationToken);
                        if (shortOf != null)
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = $"The warehouse does not have enough stock of {shortOf} to send this order. Correct the stock first.",
                                ResultMessageType = ResultMessageType.Error
                            });
                            return false;
                        }
                    }

                    if (parameters.NewStatus == OrderStatus.Cancelled && oldStatus != OrderStatus.Cancelled)
                    {
                        var nowUtc = DateTime.UtcNow;
                        var claimedRows = await db.Orders
                            .Where(o => o.Id == order.Id &&
                                        o.Status == oldStatus &&
                                        o.Status != OrderStatus.Cancelled &&
                                        o.Status != OrderStatus.Shipped &&
                                        o.Status != OrderStatus.Completed)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(o => o.Status, OrderStatus.Cancelled)
                                .SetProperty(o => o.CancelledDate, nowUtc)
                                .SetProperty(o => o.DateUpdated, nowUtc),
                                cancellationToken);

                        if (claimedRows == 0)
                        {
                            result.Messages.Add(new ResultMessage
                            {
                                Message = "Order status was modified concurrently and could not be cancelled",
                                ResultMessageType = ResultMessageType.Warning
                            });
                            return false;
                        }

                        pendingStockReleases.AddRange(await CollectOrderStockReleasesAsync(db, order, cancellationToken));
                        await CancelPreparingShipmentsAndCollectReversalsAsync(db, order, pendingStockReversals, cancellationToken);
                    }

                    await statusHandler.OnStatusChangingAsync(order, oldStatus, parameters.NewStatus, cancellationToken);

                    await OrderHoldState.SetStatusAsync(
                        db,
                        order,
                        parameters.NewStatus,
                        parameters.RequestedBy,
                        parameters.HoldDetails ?? new OrderHoldDetails(parameters.InternalReason ?? parameters.Reason, StaffName: null),
                        cancellationToken);
                    if (parameters.GetStaffNote() is { } staffNote)
                    {
                        order.Invoice!.Notes.Add(staffNote);
                        order.Invoice.DateUpdated = DateTime.UtcNow;
                    }
                    if (!string.IsNullOrWhiteSpace(parameters.Reason) && parameters.NewStatus == OrderStatus.Cancelled)
                    {
                        order.CancellationReason = parameters.Reason;
                    }
                    if (!string.IsNullOrWhiteSpace(parameters.Reason))
                    {
                        order.InternalNotes = (order.InternalNotes ?? "") + $"\n[{DateTime.UtcNow:yyyy-MM-dd HH:mm}] Status change to {parameters.NewStatus}: {parameters.Reason}";
                    }

                    // After the staff note: a note that is newer than the mark stops the work
                    await PaidOrderSubmission.StartAfterWaitAsync(db, order, oldStatus, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    await statusHandler.OnStatusChangedAsync(order, oldStatus, parameters.NewStatus, cancellationToken);

                    logger.LogInformation("Order {OrderId} status updated from {OldStatus} to {NewStatus}",
                        parameters.OrderId, oldStatus, parameters.NewStatus);

                    updatedOrder = order;
                    previousStatus = oldStatus;
                    result.ResultObject = true;
                    return true;
                });

                if (saved)
                {
                    scope.Complete();
                }
            }

            if (saved)
            {
                await ReleaseStockItemsOutsideScopeAsync(pendingStockReleases, "order status cancellation", CancellationToken.None);
                await ReverseStockItemsOutsideScopeAsync(pendingStockReversals, "order status cancellation", CancellationToken.None);
                if (leaving.Count > 0 &&
                    !await new StatusStock(efCoreScopeProvider, inventoryService, logger).TakeAsync(updatedOrder!, leaving, parameters.NewStatus))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "The status was changed, but not all items could be taken from stock. Check the stock of this order.",
                        ResultMessageType = ResultMessageType.Warning
                    });
                }
            }
        }, cancellationToken, goOnWhenBusy: logger);

        if (saved && updatedOrder != null && previousStatus.HasValue)
        {
            // Publish post-persistence notifications strictly after scope completion and outside per-invoice lock
            try
            {
                await notificationPublisher.PublishAsync(
                    new OrderStatusChangedNotification(updatedOrder, previousStatus.Value, parameters.NewStatus, parameters.Reason),
                    cancellationToken);

                if (updatedOrder.Invoice != null)
                {
                    await notificationPublisher.PublishAsync(
                        new InvoiceAggregateChangedNotification(updatedOrder.Invoice, AggregateChangeType.Updated, AggregateChangeSource.Order, updatedOrder),
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing post-status-change notifications for order {OrderId}.", updatedOrder.Id);
            }
        }

        return result;
    }

    public async Task<CrudResult<bool>> CancelOrderAsync(
        Guid orderId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        // Resolve owning invoice ID in a short read-only scope so concurrent order/invoice cancellations
        // and edits serialize on the shared per-invoice lock.
        var invoiceIdForLock = await ReadAsync(
            db => db.Orders
                .AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => (Guid?)o.InvoiceId)
                .FirstOrDefaultAsync(cancellationToken),
            $"Reading order {orderId}",
            cancellationToken);

        if (!invoiceIdForLock.HasValue)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Order {orderId} not found",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        Order? cancelledOrder = null;
        OrderStatus? previousStatus = null;
        Invoice? autoCancelledInvoice = null;
        string? autoCancelReason = null;
        var autoCancelledCount = 0;
        var saved = false;

        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceIdForLock.Value, async () =>
        {
            // Phase 1: Read-only pre-check so cancelable OrderStatusChangingNotification runs outside write scope.
            var precheckOrder = await ReadAsync(
                async db =>
                {
                    var order = await db.Orders
                        .AsNoTracking()
                        .Include(o => o.LineItems)
                        .Include(o => o.Shipments)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
                    if (order != null)
                    {
                        // Read separately: joined to the order it can deadlock with an invoice edit on SQL Server.
                        order.Invoice = await db.Invoices
                            .AsNoTracking()
                            .FirstOrDefaultAsync(i => i.Id == order.InvoiceId, cancellationToken);
                    }

                    return order;
                },
                $"Reading order {orderId}",
                cancellationToken);

            if (precheckOrder == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Order {orderId} not found",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            if (precheckOrder.Status == OrderStatus.Shipped || precheckOrder.Status == OrderStatus.Completed)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot cancel an order that has already been shipped or completed",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            if (precheckOrder.Status == OrderStatus.Cancelled)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Order is already cancelled",
                    ResultMessageType = ResultMessageType.Warning
                });
                result.ResultObject = true;
                return;
            }

            var precheckCanTransition = await statusHandler.CanTransitionAsync(precheckOrder, OrderStatus.Cancelled, cancellationToken);
            if (!precheckCanTransition)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Cannot transition order from {precheckOrder.Status} to {OrderStatus.Cancelled}",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            await EnsureStoreSettingsReadableAsync(precheckOrder.Invoice?.StoreId, cancellationToken);

            var changingNotification = new OrderStatusChangingNotification(precheckOrder, precheckOrder.Status, OrderStatus.Cancelled, reason);
            if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = changingNotification.CancelReason ?? "Order cancellation was prevented by a handler",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            List<StockReleaseItem> pendingStockReleases = [];
            List<StockReversalItem> pendingStockReversals = [];

            // Phase 2: Short write scope with atomic SQL conditional state claim (cross-node safe).
            await TransientDatabaseRetry.ExecuteAsync(
                SaveAsync, logger, $"Cancelling order {orderId}", cancellationToken, retriesSqliteLocks: false);

            async Task SaveAsync()
            {
                // A deadlock has undone everything that the try before it did
                pendingStockReleases.Clear();
                pendingStockReversals.Clear();
                saved = false;
                cancelledOrder = null;
                previousStatus = null;
                autoCancelledInvoice = null;
                result.ResultObject = false;
                using var scope = efCoreScopeProvider.CreateScope();
                saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireAsync(db, orderId, cancellationToken, changesOrderFirst: true);

                    var order = await OwnOrderRows.LoadOrderAsync(db, orderId, cancellationToken);

                    if (order == null)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Order {orderId} not found",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    if (order.Status == OrderStatus.Shipped || order.Status == OrderStatus.Completed)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Cannot cancel an order that has already been shipped or completed",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    if (order.Status == OrderStatus.Cancelled)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Order is already cancelled",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        result.ResultObject = true;
                        return false;
                    }

                    var canTransition = await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken);
                    if (!canTransition)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Cannot transition order from {order.Status} to {OrderStatus.Cancelled}",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    var oldStatus = order.Status;
                    var nowUtc = DateTime.UtcNow;

                    // Atomically claim the transition in SQL so concurrent cross-node cancellations cannot double-release stock.
                    var claimedRows = await db.Orders
                        .Where(o => o.Id == orderId &&
                                    o.Status == oldStatus &&
                                    o.Status != OrderStatus.Cancelled &&
                                    o.Status != OrderStatus.Shipped &&
                                    o.Status != OrderStatus.Completed)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(o => o.Status, OrderStatus.Cancelled)
                            .SetProperty(o => o.CancellationReason, reason)
                            .SetProperty(o => o.CancelledDate, nowUtc)
                            .SetProperty(o => o.DateUpdated, nowUtc),
                            cancellationToken);

                    if (claimedRows == 0)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Order is already cancelled",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        result.ResultObject = true;
                        return false;
                    }

                    await ReloadOrderShipmentsAsync(db, order, cancellationToken);

                    // Capture unallocated stock reservations BEFORE cancelling Preparing shipments
                    pendingStockReleases.AddRange(await CollectOrderStockReleasesAsync(db, order, cancellationToken));
                    await CancelPreparingShipmentsAndCollectReversalsAsync(db, order, pendingStockReversals, cancellationToken);

                    // Update order status to cancelled
                    await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                    OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                    order.CancellationReason = reason;
                    order.DateUpdated = nowUtc;
                    await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);

                    await db.SaveChangesAsync(cancellationToken);

                    cancelledOrder = order;
                    previousStatus = oldStatus;

                    logger.LogInformation("Order {OrderId} cancelled. Reason: {Reason}", orderId, reason);

                    // Check if all orders on the invoice are now cancelled - auto-cancel invoice if so.
                    // One by one, by primary key: a query for all of them may read the whole table on SQL Server, and
                    // then waits for an order that another cancellation has changed, which waits for this one.
                    var invoice = order.Invoice;
                    var orderIds = await db.Orders
                        .Where(o => o.InvoiceId == order.InvoiceId)
                        .Select(o => o.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var id in orderIds.Where(id => id != order.Id))
                    {
                        await db.Orders.FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
                    }

                    if (invoice != null && !invoice.IsCancelled)
                    {
                        var hasActiveOrders = (invoice.Orders ?? [])
                            .Any(o => o.Status != OrderStatus.Cancelled);

                        if (!hasActiveOrders)
                        {
                            var claimedInvoice = await db.Invoices
                                .Where(i => i.Id == invoice.Id && !i.IsCancelled)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(i => i.IsCancelled, true)
                                    .SetProperty(i => i.DateCancelled, nowUtc)
                                    .SetProperty(i => i.DateUpdated, nowUtc),
                                    cancellationToken);

                            if (claimedInvoice == 1)
                            {
                                invoice.IsCancelled = true;
                                invoice.DateCancelled = nowUtc;
                                invoice.CancellationReason = $"All orders cancelled. Last reason: {reason}";
                                invoice.CancelledBy = "System";
                                invoice.DateUpdated = nowUtc;

                                invoice.Notes.Add(new InvoiceNote
                                {
                                    DateCreated = nowUtc,
                                    Author = "System",
                                    VisibleToCustomer = false,
                                    Description = "Invoice auto-cancelled: all orders have been cancelled"
                                });

                                await db.SaveChangesAsync(cancellationToken);
                                await ReleaseBulkCouponCodesForInvoicesAsync(db, [invoice.Id], cancellationToken);

                                autoCancelledInvoice = invoice;
                                autoCancelReason = invoice.CancellationReason;
                                autoCancelledCount = (invoice.Orders ?? []).Count;

                                logger.LogInformation("Invoice {InvoiceId} auto-cancelled - all orders cancelled", invoice.Id);
                            }
                        }
                    }

                    result.ResultObject = true;
                    return true;
                });

                if (saved)
                {
                    scope.Complete();
                }
            }

            if (saved)
            {
                await ReleaseStockItemsOutsideScopeAsync(pendingStockReleases, "order cancellation", CancellationToken.None);
                await ReverseStockItemsOutsideScopeAsync(pendingStockReversals, "order cancellation", CancellationToken.None);
            }
        }, cancellationToken, goOnWhenBusy: logger);

        if (saved)
        {
            // Publish post-persistence notifications strictly after scope completion and outside per-invoice lock
            try
            {
                if (cancelledOrder != null && previousStatus.HasValue)
                {
                    await notificationPublisher.PublishAsync(
                        new OrderStatusChangedNotification(cancelledOrder, previousStatus.Value, OrderStatus.Cancelled, reason),
                        cancellationToken);

                    var invoiceForAggregate = autoCancelledInvoice ?? cancelledOrder.Invoice;
                    if (invoiceForAggregate != null)
                    {
                        await notificationPublisher.PublishAsync(
                            new InvoiceAggregateChangedNotification(
                                invoiceForAggregate,
                                AggregateChangeType.Updated,
                                AggregateChangeSource.Order,
                                cancelledOrder),
                            cancellationToken);
                    }
                }

                if (autoCancelledInvoice != null)
                {
                    await notificationPublisher.PublishAsync(
                        new InvoiceCancelledNotification(autoCancelledInvoice, autoCancelReason ?? reason, autoCancelledCount),
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing post-cancellation notifications for order {OrderId}.", orderId);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task<CrudResult<int>> CancelInvoiceAsync(
        CancelInvoiceParameters parameters,
        CancellationToken cancellationToken = default) =>
        CancelInvoiceAsync(parameters, onlyIfUnpaid: false, cancellationToken);

    /// <inheritdoc />
    public async Task<CrudResult<bool>> CancelUnpaidInvoiceAsync(
        Guid invoiceId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var cancelled = await CancelInvoiceAsync(
            new CancelInvoiceParameters { InvoiceId = invoiceId, Reason = reason },
            onlyIfUnpaid: true,
            cancellationToken);
        var result = new CrudResult<bool> { ResultObject = cancelled.ResultObject != InvoiceKeptForPayment };
        result.Messages.AddRange(cancelled.Messages);
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> NeedsSignInForPurchaseOrderAsync(string? billingEmail, CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(billingEmail) &&
        await customerService.GetByEmailAsync(billingEmail, cancellationToken) is { } customer &&
        PurchaseOrderAccount.NeedsSignIn(customer);

    /// <inheritdoc />
    public async Task<PaymentHold?> GetPaymentHoldAsync(Guid basketId, CancellationToken cancellationToken = default)
    {
        if (basketId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
            await LatePaymentHandler.LoadHoldCandidatesAsync(
                db,
                basketId,
                await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, invoiceId: null, cancellationToken),
                cancellationToken));
        scope.Complete();
        return LatePaymentHandler.GetPaymentHold(invoices, DateTime.UtcNow);
    }

    /// <inheritdoc />
    public async Task<bool> HasNoPaymentAsync(
        Guid basketId,
        DateTime? noInvoiceSinceUtc = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
            await LatePaymentHandler.LoadHoldCandidatesAsync(
                db,
                basketId,
                await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, invoiceId: null, cancellationToken),
                cancellationToken));
        scope.Complete();
        return LatePaymentHandler.GetPaymentHold(invoices, DateTime.UtcNow) == null &&
               !PaymentAttempts.HasOtherOpen(invoices, key: string.Empty) &&
               !invoices.Any(i => i.DateCreated >= noInvoiceSinceUtc);
    }

    /// <inheritdoc />
    public async Task<List<string>> GetOpenPaymentKeysAsync(Guid? basketId, Guid? invoiceId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
            await LatePaymentHandler.LoadEachAsync(
                db.Invoices.AsNoTracking().Where(i => !i.IsDeleted),
                await LatePaymentHandler.GetInvoiceIdsAsync(db, basketId, invoiceId, cancellationToken),
                cancellationToken));
        scope.Complete();
        return PaymentAttempts.GetKeysInUse(invoices);
    }

    /// <inheritdoc />
    public Task<PaymentHold?> ReleasePaymentHoldAsync(Guid basketId, CancellationToken cancellationToken = default) =>
        basketId == Guid.Empty
            ? Task.FromResult<PaymentHold?>(null)
            : ReleasePaymentHoldAsync(
                db => LatePaymentHandler.LockInvoicesAsync(db, basketId, invoiceId: null, cancellationToken),
                cancellationToken);

    /// <inheritdoc />
    public Task<PaymentHold?> ReleaseInvoicePaymentHoldAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
        ReleasePaymentHoldAsync(
            db => LatePaymentHandler.LockInvoiceAndBasketAsync(db, invoiceId, cancellationToken),
            cancellationToken);

    private async Task<PaymentHold?> ReleasePaymentHoldAsync(
        Func<MerchelloDbContext, Task<HashSet<Guid>>> lockInvoicesAsync,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var remainingHold = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var invoiceIds = await lockInvoicesAsync(db);
            var invoices = await LatePaymentHandler.LoadEachAsync(
                db.Invoices.Include(i => i.Payments).Where(i => !i.IsDeleted),
                invoiceIds,
                cancellationToken);
            var hold = LatePaymentHandler.ReleasePaymentHold(invoices, DateTime.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            return hold;
        });
        scope.Complete();
        return remainingHold;
    }

    /// <inheritdoc />
    public Task StartPaymentSessionAsync(
        Guid invoiceId,
        string? providerAlias,
        string? sessionId,
        IReadOnlyDictionary<string, string>? extendedData = null,
        CancellationToken cancellationToken = default) =>
        UpdatePaymentStateAsync(
            invoiceId,
            invoice =>
            {
                InFlightPayment.StartSession(invoice, providerAlias, sessionId);
                foreach (var (key, value) in extendedData ?? new Dictionary<string, string>())
                {
                    invoice.ExtendedData[key] = value;
                }

                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task BeginPaymentAttemptAsync(
        Guid invoiceId,
        Address billingAddress,
        Address shippingAddress,
        CancellationToken cancellationToken = default) =>
        UpdatePaymentStateAsync(
            invoiceId,
            invoice =>
            {
                var hasChanges = InFlightPayment.BeginAttempt(invoice);
                if (!CheckoutService.CheckoutAddressesMatch(invoice.BillingAddress, billingAddress))
                {
                    invoice.BillingAddress = CloneAddress(billingAddress);
                    hasChanges = true;
                }

                var deliveryAddress = InvoiceDeliveryAddress.For(invoice, shippingAddress);
                if (!CheckoutService.CheckoutAddressesMatch(invoice.ShippingAddress, deliveryAddress))
                {
                    invoice.ShippingAddress = CloneAddress(deliveryAddress);
                    hasChanges = true;
                }

                return hasChanges;
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task<bool> ResolveReturnedPaymentAsync(
        Guid invoiceId,
        string? providerAlias,
        CancellationToken cancellationToken = default)
    {
        var isInFlight = true;
        await UpdatePaymentStateAsync(
            invoiceId,
            invoice =>
            {
                isInFlight = InFlightPayment.ResolveReturn(invoice, providerAlias, DateTime.UtcNow);
                return true;
            },
            cancellationToken);
        return isInFlight;
    }

    /// <inheritdoc />
    public Task RecordFailedReturnAsync(
        Guid invoiceId,
        string? providerAlias,
        string? transactionId,
        CancellationToken cancellationToken = default) =>
        UpdatePaymentStateAsync(
            invoiceId,
            invoice => InFlightPayment.RecordFailure(invoice, providerAlias, transactionId, DateTime.UtcNow),
            cancellationToken);

    /// <inheritdoc />
    public Task AbandonPaymentAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
        UpdatePaymentStateAsync(
            invoiceId,
            invoice =>
            {
                InFlightPayment.Clear(invoice);
                PaymentAttempts.Release(invoice);
                return true;
            },
            cancellationToken);

    /// <param name="invoiceId">The invoice to change.</param>
    /// <param name="update">Changes the invoice and returns whether there is anything to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task UpdatePaymentStateAsync(Guid invoiceId, Func<Invoice, bool> update, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
            var invoice = await db.Invoices.Include(i => i.Orders).FirstOrDefaultAsync(
                i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled,
                cancellationToken);
            if (invoice == null || !update(invoice))
            {
                return false;
            }

            invoice.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    private async Task<CrudResult<int>> CancelInvoiceAsync(
        CancelInvoiceParameters parameters,
        bool onlyIfUnpaid,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<int>();
        Invoice? cancelledInvoice = null;
        var invoiceMarkedCancelled = false;
        List<(Order Order, OrderStatus OldStatus)> cancelledOrders = [];
        var saved = false;

        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            // Phase 1: Read-only pre-check so InvoiceCancellingNotification runs strictly outside write EFCoreScope.
            var precheckInvoice = await ReadAsync(
                db => db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.Shipments)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken),
                $"Reading invoice {parameters.InvoiceId}",
                cancellationToken);

            if (precheckInvoice == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Invoice {parameters.InvoiceId} not found",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            if (precheckInvoice.IsCancelled)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Invoice is already cancelled",
                    ResultMessageType = ResultMessageType.Warning
                });
                result.ResultObject = 0;
                return;
            }

            if (precheckInvoice.IsDeleted)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot cancel a deleted invoice",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            var precheckOrders = precheckInvoice.Orders?.ToList() ?? [];
            var precheckCancellable = precheckOrders
                .Where(o => o.Status != OrderStatus.Shipped &&
                            o.Status != OrderStatus.PartiallyShipped &&
                            o.Status != OrderStatus.Completed &&
                            o.Status != OrderStatus.Cancelled)
                .ToList();
            var precheckHasNonCancellableActiveOrders = precheckOrders.Any(o =>
                o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed);

            if (precheckCancellable.Count == 0 && precheckHasNonCancellableActiveOrders)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot cancel invoice because all active orders have already been shipped or completed",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            await EnsureStoreSettingsReadableAsync(precheckInvoice.StoreId, cancellationToken);

            // Publish cancelable notification outside any open EFCoreScope
            var cancellingNotification = new InvoiceCancellingNotification(precheckInvoice, parameters.Reason);
            if (await notificationPublisher.PublishCancelableAsync(cancellingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = cancellingNotification.CancelReason ?? "Invoice cancellation was prevented by a handler",
                    ResultMessageType = ResultMessageType.Error
                });
                return;
            }

            List<StockReleaseItem> pendingStockReleases = [];
            List<StockReversalItem> pendingStockReversals = [];

            // Phase 2: Short write scope with atomic SQL conditional state claims (cross-node safe).
            await TransientDatabaseRetry.ExecuteAsync(
                SaveAsync, logger, $"Cancelling invoice {parameters.InvoiceId}", cancellationToken, retriesSqliteLocks: false);

            async Task SaveAsync()
            {
                // A deadlock has undone everything that the try before it did
                pendingStockReleases.Clear();
                pendingStockReversals.Clear();
                cancelledOrders.Clear();
                invoiceMarkedCancelled = false;
                using var scope = efCoreScopeProvider.CreateScope();
                saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    await OrderRowLock.AcquireInvoiceAsync(db, parameters.InvoiceId, cancellationToken, changesOrderFirst: true);
                    if (onlyIfUnpaid)
                    {
                        var current = await db.Invoices
                            .AsNoTracking()
                            .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);
                        var payments = await OwnOrderRows.GetPayments(db, parameters.InvoiceId)
                            .AsNoTracking()
                            .ToListAsync(cancellationToken);
                        if (current != null &&
                            (HasSuccessfulPayment(payments) ||
                             UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(current, DateTime.UtcNow)))
                        {
                            result.ResultObject = InvoiceKeptForPayment;
                            return false;
                        }
                    }

                    var invoice = await db.Invoices
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken);

                    if (invoice == null)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Invoice {parameters.InvoiceId} not found",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    await OwnOrderRows.LoadOrdersAsync(db, invoice, cancellationToken);

                    if (invoice.IsCancelled)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Invoice is already cancelled",
                            ResultMessageType = ResultMessageType.Warning
                        });
                        result.ResultObject = 0;
                        return false;
                    }

                    if (invoice.IsDeleted)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Cannot cancel a deleted invoice",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    // Get orders that can be cancelled (not shipped, partially shipped, completed, or already cancelled)
                    var cancellableOrders = (invoice.Orders ?? [])
                        .Where(o => o.Status != OrderStatus.Shipped &&
                                    o.Status != OrderStatus.PartiallyShipped &&
                                    o.Status != OrderStatus.Completed &&
                                    o.Status != OrderStatus.Cancelled)
                        .ToList();

                    var cancelledCount = 0;
                    foreach (var order in cancellableOrders)
                    {
                        var canTransition = await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken);
                        if (!canTransition)
                        {
                            continue;
                        }

                        var oldStatus = order.Status;
                        var nowUtc = DateTime.UtcNow;
                        var orderCancelReason = $"Invoice cancelled: {parameters.Reason}";

                        // Atomically claim each order transition in SQL so concurrent cross-node cancellations cannot double-release stock.
                        var claimedOrder = await db.Orders
                            .Where(o => o.Id == order.Id &&
                                        o.Status == oldStatus &&
                                        o.Status != OrderStatus.Cancelled &&
                                        o.Status != OrderStatus.Shipped &&
                                        o.Status != OrderStatus.PartiallyShipped &&
                                        o.Status != OrderStatus.Completed)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(o => o.Status, OrderStatus.Cancelled)
                                .SetProperty(o => o.CancellationReason, orderCancelReason)
                                .SetProperty(o => o.CancelledDate, nowUtc)
                                .SetProperty(o => o.DateUpdated, nowUtc),
                                cancellationToken);

                        if (claimedOrder == 0)
                        {
                            continue;
                        }

                        await ReloadOrderShipmentsAsync(db, order, cancellationToken);

                        // Capture unallocated stock reservations BEFORE cancelling Preparing shipments
                        pendingStockReleases.AddRange(await CollectOrderStockReleasesAsync(db, order, cancellationToken));

                        // Cancel any Preparing shipments and capture their allocated stock reversals
                        await CancelPreparingShipmentsAndCollectReversalsAsync(db, order, pendingStockReversals, cancellationToken);

                        await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                        OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                        order.CancellationReason = orderCancelReason;
                        order.DateUpdated = nowUtc;
                        await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                        cancelledOrders.Add((order, oldStatus));
                        cancelledCount++;
                    }

                    var allOrdersCancelled = (invoice.Orders ?? []).All(o => o.Status == OrderStatus.Cancelled);
                    if (!allOrdersCancelled && cancelledCount == 0)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Cannot cancel invoice because active orders have already been shipped or completed",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    var invoiceNowUtc = DateTime.UtcNow;
                    if (allOrdersCancelled)
                    {
                        var claimedInvoice = await db.Invoices
                            .Where(i => i.Id == invoice.Id && !i.IsCancelled)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(i => i.IsCancelled, true)
                                .SetProperty(i => i.DateCancelled, invoiceNowUtc)
                                .SetProperty(i => i.DateUpdated, invoiceNowUtc),
                                cancellationToken);

                        if (claimedInvoice == 0)
                        {
                            if (cancelledCount == 0)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = "Invoice is already cancelled",
                                    ResultMessageType = ResultMessageType.Warning
                                });
                                result.ResultObject = 0;
                                return false;
                            }
                        }
                        else
                        {
                            invoice.IsCancelled = true;
                            invoice.DateCancelled = invoiceNowUtc;
                            invoice.CancellationReason = parameters.Reason;
                            invoice.CancelledBy = parameters.AuthorName ?? "System";
                            invoice.DateUpdated = invoiceNowUtc;

                            invoice.Notes.Add(new InvoiceNote
                            {
                                DateCreated = invoiceNowUtc,
                                AuthorId = parameters.AuthorId,
                                Author = parameters.AuthorName ?? "System",
                                VisibleToCustomer = false,
                                Description = $"Invoice cancelled: {parameters.Reason}. {cancelledCount} order(s) cancelled."
                            });

                            await db.SaveChangesAsync(cancellationToken);

                            // Release any single-use / pooled bulk coupon code redeemed on this cancelled invoice
                            await ReleaseBulkCouponCodesForInvoicesAsync(db, [invoice.Id], cancellationToken);

                            invoiceMarkedCancelled = true;
                        }

                        logger.LogInformation(
                            "Invoice {InvoiceId} cancelled. Reason: {Reason}. Orders cancelled: {Count}",
                            parameters.InvoiceId, parameters.Reason, cancelledCount);
                    }
                    else
                    {
                        // Preserve IsCancelled = false when Shipped/PartiallyShipped/Completed orders remain active
                        // so financial reporting and customer statements do not drop shipped revenue/AR.
                        invoice.DateUpdated = invoiceNowUtc;
                        invoice.Notes.Add(new InvoiceNote
                        {
                            DateCreated = invoiceNowUtc,
                            AuthorId = parameters.AuthorId,
                            Author = parameters.AuthorName ?? "System",
                            VisibleToCustomer = false,
                            Description = $"Partial cancellation: {parameters.Reason}. {cancelledCount} order(s) cancelled; invoice remains active because shipped or completed orders exist."
                        });

                        await db.SaveChangesAsync(cancellationToken);

                        logger.LogInformation(
                            "Invoice {InvoiceId} partially cancelled ({Count} unshipped order(s) cancelled; invoice kept active due to remaining shipped/completed orders). Reason: {Reason}",
                            parameters.InvoiceId, cancelledCount, parameters.Reason);
                    }

                    cancelledInvoice = invoice;
                    result.ResultObject = cancelledCount;
                    return true;
                });

                if (saved)
                {
                    scope.Complete();
                }
            }

            if (saved)
            {
                await ReleaseStockItemsOutsideScopeAsync(pendingStockReleases, "invoice cancellation", CancellationToken.None);
                await ReverseStockItemsOutsideScopeAsync(pendingStockReversals, "invoice cancellation", CancellationToken.None);
            }
        }, cancellationToken, goOnWhenBusy: logger);

        if (saved)
        {
            // Publish post-persistence notifications strictly after scope completion and outside per-invoice lock
            var isReplacedByCheckout = parameters.Reason == LatePaymentHandler.CheckoutDetailsChangedReason;
            try
            {
                foreach (var (order, oldStatus) in cancelledOrders)
                {
                    await notificationPublisher.PublishAsync(
                        new OrderStatusChangedNotification(order, oldStatus, OrderStatus.Cancelled, order.CancellationReason)
                        {
                            SuppressCustomerMessages = isReplacedByCheckout
                        },
                        cancellationToken);
                }

                if (cancelledInvoice != null)
                {
                    if (invoiceMarkedCancelled)
                    {
                        await notificationPublisher.PublishAsync(
                            new InvoiceCancelledNotification(cancelledInvoice, parameters.Reason, result.ResultObject)
                            {
                                SuppressCustomerMessages = isReplacedByCheckout
                            },
                            cancellationToken);
                    }

                    await notificationPublisher.PublishAsync(
                        new InvoiceAggregateChangedNotification(
                            cancelledInvoice,
                            AggregateChangeType.Updated,
                            AggregateChangeSource.Invoice,
                            cancelledInvoice),
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing post-cancellation notifications for invoice {InvoiceId}.", parameters.InvoiceId);
            }
        }

        return result;
    }

    public async Task<Order?> GetOrderWithDetailsAsync(
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .AsNoTracking()
                .Include(o => o.Invoice)
                .Include(o => o.CustomOrderStatus)
                .Include(o => o.LineItems)
                .Include(o => o.Shipments)
                .AsSplitQuery()
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<PaginatedList<Invoice>> QueryInvoices(
        InvoiceQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        // Check if payment status filtering is needed
        var hasPaymentFilter = parameters.PaymentStatusFilter.HasValue &&
                               parameters.PaymentStatusFilter != InvoicePaymentStatusFilter.All;

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Build base query
            IQueryable<Invoice> query = db.Invoices.ApplyStoreScope(storeContext, i => i.StoreId);

            if (parameters.NoTracking)
            {
                query = query.AsNoTracking();
            }

            // Exclude soft-deleted invoices by default
            if (!parameters.IncludeDeleted)
            {
                query = query.Where(i => !i.IsDeleted);
            }

            // Apply archive status filter (Active by default so archived orders stay out of the main queue)
            if (parameters.ArchiveStatusFilter == InvoiceArchiveStatusFilter.Active)
            {
                query = query.Where(i => !i.IsArchived);
            }
            else if (parameters.ArchiveStatusFilter == InvoiceArchiveStatusFilter.Archived)
            {
                query = query.Where(i => i.IsArchived);
            }

            // Apply cancellation status filter
            if (parameters.CancellationStatusFilter == InvoiceCancellationStatusFilter.Active)
            {
                query = query.Where(i => !i.IsCancelled);
            }
            else if (parameters.CancellationStatusFilter == InvoiceCancellationStatusFilter.Cancelled)
            {
                query = query.Where(i => i.IsCancelled);
            }
            // InvoiceCancellationStatusFilter.All - no filter applied

            // Apply fulfillment status filter (DB-level, works across all databases)
            if (parameters.FulfillmentStatusFilter.HasValue && parameters.FulfillmentStatusFilter != InvoiceFulfillmentStatusFilter.All)
            {
                if (parameters.FulfillmentStatusFilter == InvoiceFulfillmentStatusFilter.Unfulfilled)
                {
                    query = query.Where(i =>
                        !i.IsCancelled &&
                        i.Orders!.Any(o =>
                            o.Status != OrderStatus.Completed &&
                            o.Status != OrderStatus.Shipped &&
                            o.Status != OrderStatus.Cancelled));
                }
                else if (parameters.FulfillmentStatusFilter == InvoiceFulfillmentStatusFilter.Fulfilled)
                {
                    query = query.Where(i =>
                        !i.IsCancelled &&
                        i.Orders!.Any() &&
                        i.Orders!.All(o =>
                            o.Status == OrderStatus.Completed || o.Status == OrderStatus.Shipped));
                }
            }

            // Apply search filter
            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var search = parameters.Search.ToLower().Trim();
                if (parameters.CanSearchCustomerEmail)
                {
                    query = query.Where(i =>
                        i.InvoiceNumber.ToLower().Contains(search) ||
                        (i.PurchaseOrder != null && i.PurchaseOrder.ToLower().Contains(search)) ||
                        (i.BillingAddress.Name != null && i.BillingAddress.Name.ToLower().Contains(search)) ||
                        (i.BillingAddress.PostalCode != null && i.BillingAddress.PostalCode.ToLower().Contains(search)) ||
                        (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower().Contains(search)) ||
                        (i.ShippingAddress.Name != null && i.ShippingAddress.Name.ToLower().Contains(search)) ||
                        (i.ShippingAddress.PostalCode != null && i.ShippingAddress.PostalCode.ToLower().Contains(search)) ||
                        (i.ShippingAddress.Email != null && i.ShippingAddress.Email.ToLower().Contains(search)));
                }
                else
                {
                    query = query.Where(i =>
                        i.InvoiceNumber.ToLower().Contains(search) ||
                        (i.PurchaseOrder != null && i.PurchaseOrder.ToLower().Contains(search)));
                }
            }

            // Apply customer filter
            if (parameters.CustomerId.HasValue)
            {
                query = query.Where(i => i.CustomerId == parameters.CustomerId.Value);
            }

            // Apply channel filter
            if (!string.IsNullOrWhiteSpace(parameters.Channel))
            {
                var channelLower = parameters.Channel.Trim().ToLower();
                query = query.Where(i => i.Channel != null && i.Channel.ToLower() == channelLower);
            }

            // Apply custom order status filter
            if (parameters.CustomOrderStatusId.HasValue)
            {
                var customStatusId = parameters.CustomOrderStatusId.Value;
                query = query.Where(i => i.Orders!.Any(o => o.CustomOrderStatusId == customStatusId));
            }

            // Apply warehouse filter
            if (parameters.WarehouseId.HasValue)
            {
                var warehouseId = parameters.WarehouseId.Value;
                query = query.Where(i => i.Orders!.Any(o => o.WarehouseId == warehouseId));
            }

            // Apply payment provider filter
            if (!string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias))
            {
                var providerLower = parameters.PaymentProviderAlias.Trim().ToLower();
                query = query.Where(i => i.Payments!.Any(p =>
                    p.PaymentProviderAlias != null && p.PaymentProviderAlias.ToLower() == providerLower));
            }

            // Apply currency filter
            if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode))
            {
                var currencyCode = parameters.CurrencyCode.Trim().ToUpperInvariant();
                query = query.Where(i => i.CurrencyCode == currencyCode);
            }

            // Apply date range filters
            if (parameters.DateFrom.HasValue)
            {
                query = query.Where(i => i.DateCreated >= parameters.DateFrom.Value);
            }
            if (parameters.DateTo.HasValue)
            {
                query = query.Where(i => i.DateCreated <= parameters.DateTo.Value);
            }

            // Apply source type filter (Invoice.Source is JSON-converted, so evaluate minimal projection safely on SQLite + SQL Server)
            if (!string.IsNullOrWhiteSpace(parameters.SourceType))
            {
                var targetSourceType = parameters.SourceType.Trim();
                var sourceCandidates = await query
                    .Where(i => i.Source != null)
                    .Select(i => new { i.Id, i.Source })
                    .ToListAsync(cancellationToken);

                var matchedSourceIds = sourceCandidates
                    .Where(x => string.Equals(x.Source?.Type, targetSourceType, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Id)
                    .ToList();

                if (matchedSourceIds.Count == 0)
                {
                    return new PaginatedList<Invoice>([], 0, parameters.CurrentPage, parameters.AmountPerPage);
                }

                query = query.Where(i => matchedSourceIds.Contains(i.Id));
            }

            // Apply exact case-insensitive tag filter (TagsJson is JSON-serialized; pre-filter in SQL then exact-match in memory)
            if (!string.IsNullOrWhiteSpace(parameters.Tag))
            {
                var targetTag = parameters.Tag.Trim();
                var tagQuery = query.Where(i => i.TagsJson != null && i.TagsJson != "");
                var isAsciiSafe = !targetTag.Any(ch => ch < 32 || ch > 127 || ch is '"' or '\'' or '\\' or '<' or '>' or '&' or '+');
                if (isAsciiSafe)
                {
                    var loweredTag = targetTag.ToLowerInvariant();
                    tagQuery = tagQuery.Where(i => i.TagsJson!.ToLower().Contains(loweredTag));
                }

                var tagCandidates = await tagQuery
                    .Select(i => new { i.Id, i.TagsJson })
                    .ToListAsync(cancellationToken);

                var matchedTagIds = tagCandidates
                    .Where(x => InvoiceTagHelper.ContainsTag(x.TagsJson, targetTag))
                    .Select(x => x.Id)
                    .ToList();

                if (matchedTagIds.Count == 0)
                {
                    return new PaginatedList<Invoice>([], 0, parameters.CurrentPage, parameters.AmountPerPage);
                }

                query = query.Where(i => matchedTagIds.Contains(i.Id));
            }

            // Apply payment status filter at the DB level using double aggregates (SQLite & SQL Server compatible)
            // aligned with IPaymentService.CalculatePaymentStatus semantics.
            if (hasPaymentFilter)
            {
                const double eps = 0.00001;
                var paymentTotalsByInvoice = db.Payments
                    .AsNoTracking()
                    .Where(p => p.PaymentSuccess &&
                                (p.PaymentType == PaymentType.Payment ||
                                 p.PaymentType == PaymentType.Refund ||
                                 p.PaymentType == PaymentType.PartialRefund ||
                                 p.PaymentType == PaymentType.Chargeback))
                    .Select(p => new
                    {
                        p.InvoiceId,
                        PaidAmount = p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured
                            ? (double)p.Amount
                            : 0.0,
                        RefundAmount = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                            ? Math.Abs((double)p.Amount)
                            : 0.0,
                        ChargebackAmount = p.PaymentType == PaymentType.Chargeback
                            ? Math.Abs((double)p.Amount)
                            : 0.0
                    })
                    .GroupBy(p => p.InvoiceId)
                    .Select(g => new
                    {
                        InvoiceId = g.Key,
                        TotalPaid = g.Sum(x => x.PaidAmount),
                        TotalRefunded = g.Sum(x => x.RefundAmount),
                        TotalChargedBack = g.Sum(x => x.ChargebackAmount)
                    });

                query = parameters.PaymentStatusFilter switch
                {
                    InvoicePaymentStatusFilter.Paid =>
                        from i in query
                        join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                        from pt in ptJoin.DefaultIfEmpty()
                        let totalPaid = (double?)pt.TotalPaid ?? 0.0
                        let totalRefunded = (double?)pt.TotalRefunded ?? 0.0
                        let totalChargedBack = (double?)pt.TotalChargedBack ?? 0.0
                        let netPaid = totalPaid - totalRefunded - totalChargedBack
                        where totalChargedBack <= eps &&
                              ((totalRefunded > eps && netPaid > eps) ||
                               (totalRefunded <= eps && netPaid >= (double)i.Total - eps))
                        select i,
                    InvoicePaymentStatusFilter.Unpaid =>
                        from i in query
                        join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                        from pt in ptJoin.DefaultIfEmpty()
                        let totalPaid = (double?)pt.TotalPaid ?? 0.0
                        let totalRefunded = (double?)pt.TotalRefunded ?? 0.0
                        let totalChargedBack = (double?)pt.TotalChargedBack ?? 0.0
                        let netPaid = totalPaid - totalRefunded - totalChargedBack
                        where totalChargedBack <= eps &&
                              totalRefunded <= eps &&
                              netPaid < (double)i.Total - eps
                        select i,
                    _ => query
                };
            }

            // Apply ordering
            query = ApplyOrdering(query, parameters.OrderBy, db.Database.IsSqlite());

            // DB-level count and single-page ID selection
            var totalCount = await query.CountAsync(cancellationToken);
            if (totalCount == 0)
            {
                return new PaginatedList<Invoice>([], 0, parameters.CurrentPage, parameters.AmountPerPage);
            }

            var pageIndex = parameters.CurrentPage - 1;
            var pageSize = parameters.AmountPerPage;

            var invoiceIds = await query
                .Skip(pageIndex * pageSize)
                .Take(pageSize)
                .Select(i => i.Id)
                .ToListAsync(cancellationToken);

            if (invoiceIds.Count == 0)
            {
                return new PaginatedList<Invoice>([], totalCount, parameters.CurrentPage, parameters.AmountPerPage);
            }

            // Hydrate full entity graph ONLY for the current page using split queries
            IQueryable<Invoice> hydrateQuery = db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => invoiceIds.Contains(i.Id))
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.CustomOrderStatus)
                .Include(i => i.Payments)
                .AsSplitQuery();

            if (parameters.NoTracking)
            {
                hydrateQuery = hydrateQuery.AsNoTracking();
            }

            var items = await hydrateQuery.ToListAsync(cancellationToken);

            // Maintain the order from the paged query (handle race condition if invoice deleted between queries)
            var itemLookup = items.ToDictionary(i => i.Id);
            var orderedItems = invoiceIds
                .Where(itemLookup.ContainsKey)
                .Select(id => itemLookup[id])
                .ToList();

            return new PaginatedList<Invoice>(orderedItems, totalCount, parameters.CurrentPage, parameters.AmountPerPage);
        });
        scope.Complete();
        return result;
    }

    private static IQueryable<Invoice> ApplyOrdering(IQueryable<Invoice> query, InvoiceOrderBy orderBy, bool isSqlite)
    {
        return orderBy switch
        {
            InvoiceOrderBy.DateAsc => query.OrderBy(i => i.DateCreated),
            InvoiceOrderBy.DateDesc => query.OrderByDescending(i => i.DateCreated),
            // SQLite decimal ordering can translate to ef_compare, which may be unavailable
            // in some runtime setups. Cast to double for provider-safe ordering.
            InvoiceOrderBy.TotalAsc => isSqlite
                ? query.OrderBy(i => (double)(i.TotalInStoreCurrency ?? i.Total))
                : query.OrderBy(i => i.TotalInStoreCurrency ?? i.Total),
            InvoiceOrderBy.TotalDesc => isSqlite
                ? query.OrderByDescending(i => (double)(i.TotalInStoreCurrency ?? i.Total))
                : query.OrderByDescending(i => i.TotalInStoreCurrency ?? i.Total),
            InvoiceOrderBy.CustomerAsc => query.OrderBy(i => i.BillingAddress.Name),
            InvoiceOrderBy.CustomerDesc => query.OrderByDescending(i => i.BillingAddress.Name),
            InvoiceOrderBy.InvoiceNumberAsc => query.OrderBy(i => i.InvoiceNumber),
            InvoiceOrderBy.InvoiceNumberDesc => query.OrderByDescending(i => i.InvoiceNumber),
            _ => query.OrderByDescending(i => i.DateCreated)
        };
    }

    /// <inheritdoc />
    public async Task<Invoice?> GetInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.Shipments)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.FulfilmentProviderConfiguration)
                .Include(i => i.Orders)!
                    .ThenInclude(o => o.CustomOrderStatus)
                .Include(i => i.Payments)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<int> SoftDeleteInvoicesAsync(
        IEnumerable<Guid> invoiceIds,
        CancellationToken cancellationToken = default) =>
        (await DeleteInvoicesAsync(invoiceIds, cancellationToken)).DeletedCount;

    /// <inheritdoc />
    public Task<InvoiceDeletionResult> DeleteInvoicesAsync(
        IEnumerable<Guid> invoiceIds,
        CancellationToken cancellationToken = default) =>
        DeleteInvoicesAsync(invoiceIds, isSecondTry: false, cancellationToken);

    private async Task<InvoiceDeletionResult> DeleteInvoicesAsync(
        IEnumerable<Guid> invoiceIds,
        bool isSecondTry,
        CancellationToken cancellationToken)
    {
        var distinctIds = invoiceIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        if (distinctIds.Count == 0)
        {
            return new InvoiceDeletionResult();
        }

        var refused = new List<InvoiceDeletionRefusal>();
        var paymentLinks = new PaymentLinkCloser(efCoreScopeProvider, paymentProviderManager, logger, storeContext, multiStoreService);
        void Refuse(Invoice invoice, string reason) =>
            refused.Add(new InvoiceDeletionRefusal { InvoiceId = invoice.Id, InvoiceNumber = invoice.InvoiceNumber, Reason = reason });

        var actuallyDeletedInvoices = new List<Invoice>();
        var deletedCount = 0;
        var withNewLink = new List<Guid>();

        // Acquire per-invoice locks BEFORE reading invoice/order/cancellation state so concurrent
        // cancellation, expiration, or soft-delete calls cannot double-release stock or bulk coupons.
        var hasAllLocks = false;
        try
        {
            await InvoicePaymentLocks.ExecuteLockedAllAsync(distinctIds, DeleteLockedAsync, cancellationToken);
        }
        catch (LockBusyException ex) when (!hasAllLocks)
        {
            var busyInvoices = await ReadAsync(
                db => db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                    .ToListAsync(cancellationToken),
                "Reading the invoices that were not deleted",
                cancellationToken);
            busyInvoices.ForEach(invoice => Refuse(invoice, ex.Message));
        }

        async Task DeleteLockedAsync()
        {
            hasAllLocks = true;
            List<Invoice> invoicesToDelete;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                invoicesToDelete = await readScope.ExecuteWithContextAsync(async db =>
                    await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .AsSplitQuery()
                        .Where(i => distinctIds.Contains(i.Id) && !i.IsDeleted)
                        .ToListAsync(cancellationToken));
                readScope.Complete();
            }

            if (invoicesToDelete.Count == 0)
            {
                return;
            }

            // Publish "Before" notifications outside any open EFCoreScope - handlers can cancel individual invoices
            var idsToDelete = new List<Guid>();
            foreach (var invoice in invoicesToDelete)
            {
                if (InvoiceDeletionRules.GetRefusal(invoice.Payments) is { } refusal)
                {
                    Refuse(invoice, refusal);
                    continue;
                }

                var deletingNotification = new InvoiceDeletingNotification(invoice);
                if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
                {
                    logger.LogInformation("Invoice {InvoiceId} deletion cancelled: {Reason}",
                        invoice.Id, deletingNotification.CancelReason);
                    Refuse(invoice, deletingNotification.CancelReason ?? "An extension of this site keeps this order.");
                    continue;
                }

                // Nobody would see that a deleted order can still be paid
                var (stillLive, _) = await paymentLinks.CloseAllAsync(invoice.Id, limit: PaymentLinkCloser.ShortLimit);
                if (stillLive.Count > 0)
                {
                    Refuse(invoice, InvoiceDeletionRules.DescribeStillLive(stillLive));
                    continue;
                }

                idsToDelete.Add(invoice.Id);
            }

            if (idsToDelete.Count == 0)
            {
                return;
            }

            var pendingStockReleases = new List<StockReleaseItem>();
            var pendingStockReversals = new List<StockReversalItem>();

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                deletedCount = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var now = DateTime.UtcNow;
                    var nonCancelledDeletedInvoiceIds = new List<Guid>();
                    var count = 0;

                    // A payment saved by another server is either seen below or waits for this
                    foreach (var invoiceId in idsToDelete.Order())
                    {
                        await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
                    }

                    // Reload fresh non-deleted state inside the write scope so stock & coupon release
                    // decisions always reflect the committed IsCancelled and Order.Status values.
                    var freshInvoices = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders)!
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .AsSplitQuery()
                        .Where(i => idsToDelete.Contains(i.Id) && !i.IsDeleted)
                        .ToListAsync(cancellationToken);

                    foreach (var invoice in freshInvoices)
                    {
                        if (InvoiceDeletionRules.GetRefusal(invoice.Payments) is { } refusal)
                        {
                            Refuse(invoice, refusal);
                            continue;
                        }

                        // Another server saved a link after the others were closed
                        if (PaymentLinks.GetOpen(invoice) is { Count: > 0 } newLinks)
                        {
                            if (isSecondTry)
                            {
                                Refuse(invoice, InvoiceDeletionRules.DescribeStillLive(newLinks));
                            }
                            else
                            {
                                withNewLink.Add(invoice.Id);
                            }

                            continue;
                        }

                        var claimed = await db.Invoices
                            .Where(i => i.Id == invoice.Id && !i.IsDeleted)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(i => i.IsDeleted, true)
                                .SetProperty(i => i.DateDeleted, now)
                                .SetProperty(i => i.DateUpdated, now),
                                cancellationToken);

                        if (claimed == 0)
                        {
                            continue;
                        }

                        count++;
                        actuallyDeletedInvoices.Add(invoice);

                        if (!invoice.IsCancelled)
                        {
                            nonCancelledDeletedInvoiceIds.Add(invoice.Id);
                            var activeOrders = (invoice.Orders ?? [])
                                .Where(o => o.Status != OrderStatus.Shipped &&
                                            o.Status != OrderStatus.PartiallyShipped &&
                                            o.Status != OrderStatus.Completed &&
                                            o.Status != OrderStatus.Cancelled);

                            foreach (var order in activeOrders)
                            {
                                pendingStockReleases.AddRange(await CollectOrderStockReleasesAsync(db, order, cancellationToken));
                                await CancelPreparingShipmentsAndCollectReversalsAsync(db, order, pendingStockReversals, cancellationToken);
                            }
                        }
                    }

                    if (nonCancelledDeletedInvoiceIds.Count > 0)
                    {
                        await ReleaseBulkCouponCodesForInvoicesAsync(db, nonCancelledDeletedInvoiceIds, cancellationToken);
                    }

                    logger.LogInformation("Soft-deleted {Count} invoices", count);
                    return count;
                });

                scope.Complete();
            }

            // Release unallocated stock reservations and reverse Preparing shipment allocations strictly AFTER soft-delete commits & scope disposes
            await ReleaseStockItemsOutsideScopeAsync(pendingStockReleases, "invoice soft-delete", CancellationToken.None);
            await ReverseStockItemsOutsideScopeAsync(pendingStockReversals, "invoice soft-delete", CancellationToken.None);
        }

        // Publish "After" notifications
        foreach (var invoice in actuallyDeletedInvoices)
        {
            await notificationPublisher.PublishAsync(
                new InvoiceDeletedNotification(invoice),
                cancellationToken);
        }

        if (withNewLink.Count == 0)
        {
            return new InvoiceDeletionResult { DeletedCount = deletedCount, Refused = refused };
        }

        var secondTry = await DeleteInvoicesAsync(withNewLink, isSecondTry: true, cancellationToken);
        return new InvoiceDeletionResult
        {
            DeletedCount = deletedCount + secondTry.DeletedCount,
            Refused = [.. refused, .. secondTry.Refused]
        };
    }

    /// <inheritdoc />
    public async Task<bool> InvoiceExistsAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices.AnyAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken));
        scope.Complete();
        return exists;
    }

    /// <inheritdoc />
    public async Task<CrudResult<InvoiceNote>> AddNoteAsync(
        AddInvoiceNoteParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var invoiceId = parameters.InvoiceId;
        var text = parameters.Text;
        var visibleToCustomer = parameters.VisibleToCustomer;
        var authorId = parameters.AuthorId;
        var authorName = parameters.AuthorName;

        var result = new CrudResult<InvoiceNote>();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken); // All notes are in one column
            var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);
            if (invoice == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Invoice not found",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            var note = new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Description = text.Trim(),
                AuthorId = authorId,
                Author = authorName ?? "System",
                VisibleToCustomer = visibleToCustomer
            };

            invoice.Notes ??= [];
            invoice.Notes.Add(note);
            invoice.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken);
            result.ResultObject = note;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public Task<CrudResult<Address>> UpdateBillingAddressAsync(
        Guid invoiceId,
        Address address,
        CancellationToken cancellationToken = default)
    {
        return UpdateInvoiceFieldAsync(
            invoiceId,
            invoice =>
            {
                invoice.BillingAddress = address;
                return address;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<CrudResult<Address>> UpdateShippingAddressAsync(
        Guid invoiceId,
        Address address,
        CancellationToken cancellationToken = default)
    {
        return UpdateInvoiceFieldAsync(
            invoiceId,
            invoice =>
            {
                invoice.ShippingAddress = address;
                return address;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<CrudResult<string?>> UpdatePurchaseOrderAsync(
        Guid invoiceId,
        string? purchaseOrder,
        CancellationToken cancellationToken = default)
    {
        return UpdateInvoiceFieldAsync(
            invoiceId,
            invoice =>
            {
                invoice.PurchaseOrder = purchaseOrder;
                return purchaseOrder;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CrudResult<string?>> SetPurchaseOrderWithCreditLimitAsync(
        Guid invoiceId,
        string purchaseOrder,
        Guid creditLimitCustomerId,
        Guid? basketId = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<string?>();
        var runtimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var fallbackStoreCurrency = runtimeSettings?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode;

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            await CustomerCreditDbLock.LockAsync(db, creditLimitCustomerId, cancellationToken);
            await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);

            var invoice = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);
            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return false;
            }

            if (invoice.IsCancelled)
            {
                result.AddErrorMessage("Invoice is cancelled.");
                return false;
            }

            var effectiveBasketId = basketId ?? invoice.BasketId;
            var additionalExposure = invoice.CustomerId == creditLimitCustomerId
                ? 0m
                : invoice.TotalInStoreCurrency ?? invoice.Total;

            var creditError = await CustomerCreditDbLock.CheckLimitAsync(
                db,
                _paymentService,
                currencyService,
                storeContext,
                invoice.StoreCurrencyCode ?? fallbackStoreCurrency,
                creditLimitCustomerId,
                effectiveBasketId,
                invoiceToPayId: invoice.Id,
                additionalStoreExposure: additionalExposure,
                cancellationToken);
            if (creditError != null)
            {
                result.AddErrorMessage(creditError);
                return false;
            }

            invoice.PurchaseOrder = purchaseOrder;
            invoice.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            result.ResultObject = purchaseOrder;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Dictionary<string, object>>> UpdateExtendedDataPropertyAsync(
        Guid invoiceId,
        string alias,
        string? value,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Dictionary<string, object>>();
        var normalizedAlias = alias?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedAlias))
        {
            result.AddErrorMessage("Property alias is required.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var invoice = await db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Include(i => i.Orders)
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return false;
            }

            if (invoice.Orders?.Any(o => o.GetProtectedExtendedData().ContainsKey(normalizedAlias)) == true)
            {
                result.AddErrorMessage($"Property '{normalizedAlias}' is protected and read-only.");
                return false;
            }

            invoice.ExtendedData ??= new Dictionary<string, object>();
            if (string.IsNullOrEmpty(value))
            {
                invoice.ExtendedData.Remove(normalizedAlias);
            }
            else
            {
                invoice.ExtendedData[normalizedAlias] = value;
            }

            invoice.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            result.ResultObject = new Dictionary<string, object>(invoice.ExtendedData);
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Re-reads the order's shipments AFTER its cancellation status claim, inside the same write scope.
    /// Shipment creation runs under a different in-process lock, so a shipment committed between the order
    /// read and the claim is otherwise invisible: its reservation would be released a second time and the
    /// shipment left live on a cancelled order. Already tracked shipments are detached first so the query
    /// materialises their committed values (EF Core never refreshes tracked instances).
    /// </summary>
    private static async Task ReloadOrderShipmentsAsync(
        MerchelloDbContext db,
        Order order,
        CancellationToken cancellationToken)
    {
        foreach (var staleShipment in order.Shipments?.ToList() ?? [])
        {
            db.Entry(staleShipment).State = EntityState.Detached;
        }

        order.Shipments = await OwnOrderRows.GetShipments(db, order.Id).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// What is reserved for the order, to give back when it is cancelled. Needs its line items and shipments loaded.
    /// </summary>
    internal static async Task<List<StockReleaseItem>> CollectOrderStockReleasesAsync(
        MerchelloDbContext db,
        Order order,
        CancellationToken cancellationToken) =>
        (await OrderGoods.LoadAsync(db, order, cancellationToken))
            .GetReservations(onlyParts: true)
            .Select(item => new StockReleaseItem(item.ProductId, order.WarehouseId, item.Quantity, order.Id, item.LineId))
            .ToList();

    private static Dictionary<Guid, Dictionary<Guid, int>>? TryParseShipmentExplodedBundleComponents(
        Dictionary<string, object>? extendedData)
    {
        if (extendedData == null ||
            !extendedData.TryGetValue(ExplodedBundleComponentsExtendedDataKey, out var raw) ||
            raw == null)
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is Dictionary<Guid, Dictionary<Guid, int>> typed)
        {
            return typed;
        }

        var json = unwrapped?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<Guid, int>>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<(Guid ComponentProductId, int Quantity)> TryParseLineItemExplodedBundleComponents(
        Dictionary<string, object>? extendedData,
        int lineQuantity)
    {
        var components = new List<(Guid ComponentProductId, int Quantity)>();
        if (extendedData == null ||
            !extendedData.TryGetValue(ExplodedBundleComponentsExtendedDataKey, out var raw) ||
            raw == null)
        {
            return components;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is Dictionary<Guid, int> typedDict)
        {
            foreach (var (compId, qty) in typedDict)
            {
                if (compId != Guid.Empty && qty > 0)
                {
                    components.Add((compId, qty));
                }
            }

            return components;
        }

        var json = unwrapped?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return components;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (Guid.TryParse(prop.Name, out var guidKey) && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var qty) && qty > 0)
                    {
                        components.Add((guidKey, qty));
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var nested in prop.Value.EnumerateObject())
                        {
                            if (Guid.TryParse(nested.Name, out var nestedCompId) &&
                                nested.Value.ValueKind == JsonValueKind.Number &&
                                nested.Value.TryGetInt32(out var nestedQty) &&
                                nestedQty > 0)
                            {
                                components.Add((nestedCompId, nestedQty));
                            }
                        }
                    }
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var safeLineQty = Math.Max(1, lineQuantity);
                foreach (var elem in doc.RootElement.EnumerateArray())
                {
                    if (elem.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    Guid? compId = null;
                    int? perUnitQty = null;
                    int? totalQty = null;

                    foreach (var prop in elem.EnumerateObject())
                    {
                        if (prop.Name.Equals("ComponentProductId", StringComparison.OrdinalIgnoreCase) ||
                            prop.Name.Equals("ComponentId", StringComparison.OrdinalIgnoreCase) ||
                            prop.Name.Equals("ProductId", StringComparison.OrdinalIgnoreCase))
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && Guid.TryParse(prop.Value.GetString(), out var parsed))
                            {
                                compId = parsed;
                            }
                        }
                        else if (prop.Name.Equals("ComponentQuantity", StringComparison.OrdinalIgnoreCase) ||
                                 prop.Name.Equals("QtyPerBundle", StringComparison.OrdinalIgnoreCase))
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var q))
                            {
                                perUnitQty = q;
                            }
                        }
                        else if (prop.Name.Equals("Quantity", StringComparison.OrdinalIgnoreCase))
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var q))
                            {
                                totalQty = q;
                            }
                        }
                    }

                    if (compId.HasValue && compId.Value != Guid.Empty)
                    {
                        var resolvedQty = perUnitQty.HasValue
                            ? perUnitQty.Value * safeLineQty
                            : (totalQty ?? 0) * safeLineQty;
                        if (resolvedQty > 0)
                        {
                            components.Add((compId.Value, resolvedQty));
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed extended data and fall back to standard product reversal
        }

        return components;
    }

    private async Task ReleaseStockItemsOutsideScopeAsync(
        IReadOnlyCollection<StockReleaseItem> items,
        string context,
        CancellationToken cancellationToken)
    {
        // Callers have already committed the cancellation these releases compensate for, so one failing
        // item must never strand the reservations of the remaining items.
        foreach (var item in items)
        {
            try
            {
                var releaseResult = await inventoryService.ReleaseReservationAsync(
                    item.ProductId,
                    item.WarehouseId,
                    item.Quantity,
                    cancellationToken);

                if (!releaseResult.ResultObject)
                {
                    logger.LogWarning(
                        "Failed to release stock reservation for line item {LineItemId} in order {OrderId} ({Context})",
                        item.LineItemId, item.OrderId, context);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error releasing stock reservation for line item {LineItemId} in order {OrderId} ({Context})",
                    item.LineItemId, item.OrderId, context);
            }
        }
    }

    private async Task ReleaseReservedStockCompensatingAsync(
        IReadOnlyCollection<(Guid ProductId, Guid WarehouseId, int Quantity)> reservedItems,
        string context)
    {
        foreach (var (productId, warehouseId, quantity) in reservedItems)
        {
            try
            {
                var releaseResult = await inventoryService.ReleaseReservationAsync(
                    productId,
                    warehouseId,
                    quantity,
                    CancellationToken.None);

                if (!releaseResult.ResultObject)
                {
                    logger.LogWarning(
                        "Compensating release failed for product {ProductId} in warehouse {WarehouseId}, qty {Quantity} ({Context})",
                        productId, warehouseId, quantity, context);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error during compensating stock release for product {ProductId} in warehouse {WarehouseId}, qty {Quantity} ({Context})",
                    productId, warehouseId, quantity, context);
            }
        }
    }

    private async Task<bool> SupersedeStaleUnpaidInvoicesEarlyAsync(
        Guid basketId,
        Guid? extraInvoiceIdToSupersede,
        CancellationToken cancellationToken)
    {
        List<StockReleaseItem> pendingReleases = [];
        List<(Order Order, OrderStatus Before)> supersededOrders = [];
        int supersededCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            supersededCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var (ids, releases, _) = await SupersedePreviousUnpaidInvoicesAsync(
                    db,
                    basketId != Guid.Empty ? basketId : null,
                    Guid.Empty,
                    "newer checkout attempt",
                    cancellationToken,
                    extraInvoiceIdToSupersede: extraInvoiceIdToSupersede,
                    cancelledOrders: supersededOrders);
                if (ids.Count > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    pendingReleases.AddRange(releases);
                }

                return ids.Count;
            });

            if (supersededCount > 0)
            {
                scope.Complete();
            }
        }

        // The stale invoices are already committed as cancelled: release their reservations regardless of the request token.
        await ReleaseStockItemsOutsideScopeAsync(pendingReleases, "early superseded unpaid invoice", CancellationToken.None);
        await OrderStatusChangePublisher.PublishAllAsync(
            notificationPublisher, supersededOrders, OrderStatusChangeSource.Superseded, logger);
        return pendingReleases.Count > 0;
    }

    /// <summary>
    /// Returns physical product line items on an order along with their unallocated (still reserved) quantity,
    /// subtracting quantities already allocated into non-cancelled shipments so cancelling a partially-shipped
    /// or processing order never over-releases ReservedStock held by other orders.
    /// </summary>
    private static List<(LineItem LineItem, int UnallocatedQuantity)> GetUnallocatedPhysicalLineItems(Order order)
    {
        var physicalLineItems = (order.LineItems ?? [])
            .Where(li => li.Quantity > 0 && OrderGoods.HoldsStock(li))
            .ToList();

        if (physicalLineItems.Count == 0)
        {
            return [];
        }

        var activeShipmentItems = (order.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .SelectMany(s => s.LineItems ?? [])
            .Where(sli => sli.Quantity > 0)
            .ToList();

        var orderLineItemIds = physicalLineItems.Select(li => li.Id).ToHashSet();

        // Primary tracking: shipment line items linked by exact Order LineItem.Id
        var allocatedByLineItemId = activeShipmentItems
            .Where(sli => orderLineItemIds.Contains(sli.Id))
            .GroupBy(sli => sli.Id)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        // Legacy fallback: shipment line items with generated IDs matched by ProductId
        var legacyAllocatedByProductId = activeShipmentItems
            .Where(sli => !orderLineItemIds.Contains(sli.Id) && sli.ProductId.HasValue)
            .GroupBy(sli => sli.ProductId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        List<(LineItem LineItem, int UnallocatedQuantity)> result = [];

        foreach (var lineItem in physicalLineItems)
        {
            var allocated = allocatedByLineItemId.GetValueOrDefault(lineItem.Id, 0);
            var remaining = Math.Max(0, lineItem.Quantity - allocated);

            if (remaining > 0 &&
                legacyAllocatedByProductId.TryGetValue(lineItem.ProductId!.Value, out var legacyRemaining) &&
                legacyRemaining > 0)
            {
                var consume = Math.Min(remaining, legacyRemaining);
                remaining -= consume;
                legacyAllocatedByProductId[lineItem.ProductId.Value] = legacyRemaining - consume;
            }

            if (remaining > 0)
            {
                result.Add((lineItem, remaining));
            }
        }

        return result;
    }

    private async Task<CrudResult<T>> UpdateInvoiceFieldAsync<T>(
        Guid invoiceId,
        Func<Invoice, T> applyUpdate,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<T>();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);
            if (invoice == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Invoice not found",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            result.ResultObject = applyUpdate(invoice);
            invoice.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public Task<CrudResult<Invoice>> SetDueDateAsync(
        Guid invoiceId,
        DateTime? dueDate,
        CancellationToken cancellationToken = default)
    {
        return UpdateInvoiceFieldAsync(
            invoiceId,
            invoice =>
            {
                invoice.DueDate = dueDate;
                return invoice;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CrudResult<Invoice>> BackdateInvoiceAsync(
        Guid invoiceId,
        DateTime dateCreated,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Invoice>();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var invoice = await db.Invoices
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems!)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.Shipments!)
                .Include(i => i.Payments!)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);

            if (invoice == null)
            {
                result.AddErrorMessage("Invoice not found.");
                return false;
            }

            invoice.DateCreated = dateCreated;
            invoice.DateUpdated = dateCreated;

            foreach (var order in invoice.Orders ?? [])
            {
                order.DateCreated = dateCreated;
                order.DateUpdated = dateCreated;

                foreach (var lineItem in order.LineItems ?? [])
                    lineItem.DateCreated = dateCreated;

                foreach (var shipment in order.Shipments ?? [])
                    shipment.DateCreated = dateCreated;
            }

            foreach (var payment in invoice.Payments ?? [])
                payment.DateCreated = dateCreated;

            if (invoice.Notes is { Count: > 0 })
            {
                foreach (var note in invoice.Notes)
                    note.DateCreated = dateCreated;
            }

            await db.SaveChangesAsync(cancellationToken);
            result.ResultObject = invoice;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public async Task<int> GetInvoiceCountByBillingEmailAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return 0;
        }

        return await GetInvoiceCountInternalAsync(email, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> GetInvoiceCountAsync(CancellationToken cancellationToken = default)
    {
        return await GetInvoiceCountInternalAsync(null, cancellationToken);
    }

    private async Task<int> GetInvoiceCountInternalAsync(
        string? billingEmail,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Invoices
                .AsNoTracking()
                .Where(i => !i.IsDeleted)
                .ApplyStoreScope(storeContext, i => i.StoreId);

            if (!string.IsNullOrWhiteSpace(billingEmail))
            {
                query = query.Where(i => i.BillingAddress.Email == billingEmail);
            }

            return await query.CountAsync(cancellationToken);
        });
        scope.Complete();

        return count;
    }

    /// <inheritdoc />
    public async Task<List<Invoice>> GetInvoicesByBillingEmailAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoices = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Payments)
                .AsSplitQuery()
                .Where(i => !i.IsDeleted && i.BillingAddress.Email == email)
                .OrderByDescending(i => i.DateCreated)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return invoices;
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, string>> GetShippingOptionNamesAsync(
        IEnumerable<Guid> shippingOptionIds,
        CancellationToken cancellationToken = default)
    {
        var ids = shippingOptionIds.ToList();
        if (ids.Count == 0) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingOptions
                .AsNoTracking()
                .Where(so => ids.Contains(so.Id))
                .Select(so => new { so.Id, so.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name ?? "Unknown", cancellationToken));
        scope.Complete();
        return result;
    }

    private static (bool canEdit, string? reason) CanEditInvoice(List<Order> orders)
    {
        if (!orders.Any())
        {
            return (true, null);
        }

        var allFulfilled = orders.All(o =>
            o.Status == OrderStatus.Shipped ||
            o.Status == OrderStatus.Completed);

        if (allFulfilled)
        {
            return (false, "Cannot edit a fulfilled invoice. All orders have been shipped or completed.");
        }

        var anyShipped = orders.Any(o =>
            o.Status == OrderStatus.Shipped ||
            o.Status == OrderStatus.PartiallyShipped);

        if (anyShipped)
        {
            return (false, "Cannot edit an invoice with shipped orders.");
        }

        return (true, null);
    }




    internal async Task<string?> RecalculateInvoiceTotalsAsync(
        Invoice invoice,
        List<Order> orders,
        CancellationToken ct,
        MerchelloDbContext? db = null,
        bool skipExternalTaxProvider = false,
        Address? preloadedOriginAddress = null,
        QuoteTerms? quote = null,
        bool isTaxAsQuoted = false,
        decimal? paymentFeePercentage = null)
    {
        var runtimeSettings = await GetEffectiveRuntimeSettingsAsync(ct);
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;
        var effectiveStoreCurrency = !string.IsNullOrWhiteSpace(effectiveSettings.StoreCurrencyCode)
            ? effectiveSettings.StoreCurrencyCode
            : _settings.StoreCurrencyCode;
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var roundingMode = effectiveSettings.OrderRoundingMode;
        var taxSource = effectiveSettings.TaxCalculationSource;
        var allLineItems = orders.SelectMany(o => o.LineItems ?? []).ToList();
        var rawOrderShippings = InvoiceTaxShippingHelper.ResolveRawOrderShippingCosts(orders);
        var shippingTotal = currencyService.Round(rawOrderShippings.Sum(), currencyCode);
        var taxableShippingTotal = quote != null
            ? shippingTotal
            : shippingTotal > 0
            ? await GetTaxableShippingTotalAsync(invoice, shippingTotal, ct)
            : 0m;

        var shippingAddress = invoice.ShippingAddress ?? new Address();
        var countryCode = shippingAddress.CountryCode;
        var stateCode = shippingAddress.CountyState?.RegionCode;
        var originWarehouseId = orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId
            ?? runtimeSettings?.DefaultWarehouseId;
        var originAddress = !string.IsNullOrWhiteSpace(preloadedOriginAddress?.CountryCode)
            ? preloadedOriginAddress
            : await ResolveOriginWarehouseAddressAsync(
                originWarehouseId,
                effectiveSettings,
                db,
                ct,
                fallbackToDefaultCountry: taxSource == TaxCalculationSource.Origin);
        var taxCountryCode = countryCode;
        var taxStateCode = stateCode;
        if (taxSource == TaxCalculationSource.Origin && !string.IsNullOrWhiteSpace(originAddress?.CountryCode))
        {
            taxCountryCode = originAddress.CountryCode;
            taxStateCode = originAddress.CountyState?.RegionCode;
        }

        var isTaxExempt = IsInvoiceTaxExempt(invoice);
        var taxExemptionNumber = GetInvoiceTaxExemptionNumber(invoice);
        invoice.AlignPricesIncludeTax(allLineItems, currencyService);
        var pricesIncludeTax = invoice.PricesIncludeTax;
        var shippingPricesIncludeTax = ResolveInvoiceShippingPricesIncludeTax(invoice, effectiveSettings);
        var enableCrossBorderDynamicVat = isTaxAsQuoted && quote?.ReplacesHomeTax is { } wasReplaced
            ? wasReplaced
            : effectiveSettings.ReplacesHomeTax(countryCode);

        var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            allLineItems,
            currencyService,
            currencyCode,
            pricesIncludeTax,
            roundingMode);
        var netTaxableShippingForProvider = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            allLineItems,
            shippingTotal,
            taxableShippingTotal,
            currencyService,
            currencyCode);
        var effectiveNetTaxableShipping = isTaxExempt ? 0m : netTaxableShippingForProvider;

        Dictionary<Guid, decimal>? homeTaxRatesByGroup = null;
        decimal? homeTaxRate = null;
        if (pricesIncludeTax || shippingPricesIncludeTax)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

            if (taxService != null)
            {
                homeTaxRatesByGroup = new Dictionary<Guid, decimal>();
                foreach (var groupId in allLineItems
                             .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                             .Select(li => li.TaxGroupId!.Value)
                             .Distinct())
                {
                    homeTaxRatesByGroup[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, ct);
                }
            }

            if (shippingPricesIncludeTax && taxProviderManager != null)
            {
                var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, ct);
                // Proportional mode: stays null so TaxCalculationService computes the net-weighted home rate
                homeTaxRate = HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
            }
        }

        InvoiceHomeTaxRates.Save(invoice, homeTaxRatesByGroup, pricesIncludeTax && (isTaxExempt || enableCrossBorderDynamicVat));

        // Under EnableCrossBorderDynamicVat or IsTaxExempt with gross pricing, strip embedded home VAT before calling
        // external providers so Avalara/StripeTax/TaxJar calculate destination tax or record exempt net sales matching
        // the true base net charged on the invoice.
        var stripHomeVatForExternalProvider = (enableCrossBorderDynamicVat || isTaxExempt) && (pricesIncludeTax || shippingPricesIncludeTax);
        var providerLineItems = stripHomeVatForExternalProvider && pricesIncludeTax
            ? StripEmbeddedHomeVatFromTaxableLineItems(taxableLineItems, homeTaxRatesByGroup, homeTaxRate, currencyCode)
            : taxableLineItems;
        var effectiveHomeShippingRate = ResolveEffectiveHomeShippingRate(
            allLineItems, homeTaxRatesByGroup, homeTaxRate, pricesIncludeTax);
        var providerShippingBase = isTaxExempt && shippingPricesIncludeTax
            ? netTaxableShippingForProvider
            : effectiveNetTaxableShipping;
        var providerShippingAmount = stripHomeVatForExternalProvider && shippingPricesIncludeTax && effectiveHomeShippingRate > 0m && providerShippingBase > 0m
            ? currencyService.Round(providerShippingBase / (1m + (effectiveHomeShippingRate / 100m)), currencyCode)
            : providerShippingBase;
        var taxExtendedData = ExtractTaxProviderExtendedData(invoice);

        // A quote is reported to the tax provider like any order, but keeps the tax that was quoted
        var orchestrationResult = !skipExternalTaxProvider && taxOrchestrationService != null
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = shippingAddress,
                    BillingAddress = invoice.BillingAddress,
                    OriginAddress = originAddress,
                    TaxCalculationSource = taxSource,
                    CurrencyCode = currencyCode,
                    LineItems = providerLineItems,
                    RebuildLineItems = isTaxExempt || isTaxAsQuoted || !allLineItems.HasMixedTaxBasis(pricesIncludeTax)
                        ? null
                        : lineResults =>
                        {
                            ApplyProviderLineResultsToLineItems(allLineItems, lineResults);
                            var rebuilt = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(allLineItems, currencyService, currencyCode, pricesIncludeTax, roundingMode);
                            return stripHomeVatForExternalProvider && pricesIncludeTax
                                ? StripEmbeddedHomeVatFromTaxableLineItems(rebuilt, homeTaxRatesByGroup, homeTaxRate, currencyCode)
                                : rebuilt;
                        },
                    ShippingAmount = providerShippingAmount,
                    CustomerId = invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = taxExemptionNumber,
                    TransactionDate = invoice.DateCreated,
                    ReferenceNumber = invoice.InvoiceNumber,
                    AllowEstimate = false,
                    PricesIncludeTax = pricesIncludeTax && !stripHomeVatForExternalProvider,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax && !stripHomeVatForExternalProvider,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup,
                    ExtendedData = taxExtendedData
                },
                ct)
            : TaxOrchestrationResult.Centralized();

        if (!orchestrationResult.Success)
        {
            return orchestrationResult.ErrorMessage ?? "Authoritative tax calculation failed.";
        }

        if (!isTaxAsQuoted && !orchestrationResult.UseCentralizedCalculation && orchestrationResult.ProviderResult != null)
        {
            // An exempt buyer's lines keep our own rates: prices with and without tax are compared with them.
            if (!isTaxExempt || !allLineItems.HasMixedTaxBasis(pricesIncludeTax))
            {
                ApplyProviderLineResultsToLineItems(allLineItems, orchestrationResult.ProviderResult.LineResults);
            }

            allLineItems.RecordReplacedHomeTaxRates(enableCrossBorderDynamicVat && !isTaxExempt, pricesIncludeTax, homeTaxRatesByGroup);
            var sale = new ProviderTaxedSale
            {
                LineItems = allLineItems,
                ProviderTax = orchestrationResult.ProviderResult,
                Shipping = shippingTotal,
                TaxableShipping = taxableShippingTotal,
                CurrencyCode = currencyCode,
                RoundingMode = roundingMode,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                IsTaxExempt = isTaxExempt,
                RemovesHomeTax = stripHomeVatForExternalProvider,
                HomeTaxRate = homeTaxRate,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            };
            if (paymentFeePercentage is > 0m && allLineItems.FirstOrDefault(li => li.LineItemType == LineItemType.PaymentFee) is { } percentageFee)
            {
                // Now that the provider's tax is known, the fee is taken of the amount the checkout showed
                percentageFee.Amount = currencyService.Round(
                    sale.CalculateFeeBase(lineItemService, currencyService) * (paymentFeePercentage.Value / 100m), currencyCode);
            }

            var totals = sale.Calculate(lineItemService, currencyService);
            var (providerShippingTax, providerLineTax) = (totals.ShippingTax, totals.LineTax);
            var providerTotalTax = isTaxExempt ? 0m : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            invoice.SubTotal = totals.SubTotal;
            invoice.Discount = totals.Discount;
            invoice.AdjustedSubTotal = totals.AdjustedSubTotal;
            invoice.PaymentFee = totals.PaymentFee > 0m ? totals.PaymentFee : null;
            invoice.Tax = totals.Tax;
            invoice.Total = Math.Max(0m, currencyService.Round(
                totals.Total + InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService), currencyCode));
            InvoiceTaxShippingHelper.ReconcileOrderShippingCosts(
                orders,
                rawOrderShippings,
                totals.Shipping,
                currencyCode,
                currencyService);

            var shippingRateDenominator = shippingPricesIncludeTax && !stripHomeVatForExternalProvider
                ? providerShippingAmount - orchestrationResult.ProviderResult.ShippingTax
                : providerShippingAmount;
            decimal? effectiveShippingTaxRate = !isTaxExempt && shippingRateDenominator > 0m
                ? Math.Round((orchestrationResult.ProviderResult.ShippingTax / shippingRateDenominator) * 100m, 4)
                : null;
            SetEffectiveShippingTaxRate(invoice, effectiveShippingTaxRate);
            SetInvoiceTaxMetadata(
                invoice,
                orchestrationResult.ProviderAlias,
                orchestrationResult.ProviderResult.TransactionId,
                orchestrationResult.ProviderResult.IsEstimated,
                orchestrationResult.ProviderResult.EstimationReason);
            var giftCardTotal = currencyService.Round(
                allLineItems
                    .Where(li => li.LineItemType == LineItemType.GiftCard)
                    .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity))),
                currencyCode);
            var providerNetShipping = stripHomeVatForExternalProvider && shippingPricesIncludeTax
                ? providerShippingAmount
                : (shippingPricesIncludeTax
                    ? Math.Max(0m, currencyService.Round(providerShippingAmount - providerShippingTax, currencyCode))
                    : providerShippingAmount);
            var providerNetSubTotal = pricesIncludeTax
                ? Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal - providerLineTax, currencyCode))
                : Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal, currencyCode));
            var providerCoveredTotal = currencyService.Round(providerNetSubTotal + providerNetShipping + providerTotalTax, currencyCode);
            SetInvoiceTaxLifecycleMetadata(
                invoice,
                shippingPricesIncludeTax,
                providerTotalTax,
                providerShippingTax,
                providerNetShipping,
                providerCoveredTotal);
            return null;
        }

        var isShippingTaxable = false;
        decimal? shippingTaxRate = null;

        if (!isTaxExempt && !string.IsNullOrWhiteSpace(taxCountryCode))
        {
            var shippingTaxConfiguration = (taxProviderManager != null
                ? await taxProviderManager.GetShippingTaxConfigurationAsync(
                    taxCountryCode,
                    taxStateCode,
                    ct)
                : null) ?? ShippingTaxConfigurationResult.NotTaxed();

            isShippingTaxable = shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed;
            shippingTaxRate = shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                ? shippingTaxConfiguration.Rate
                : null;
        }

        allLineItems.RecordReplacedHomeTaxRates(enableCrossBorderDynamicVat && !isTaxExempt, pricesIncludeTax, homeTaxRatesByGroup);
        CalculateLineItemsResult Calculate(List<LineItem> lineItems, bool isDeliveryTaxable, decimal? deliveryTaxRate) =>
            lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = lineItems,
                ShippingAmount = shippingTotal,
                TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : taxableShippingTotal,
                CurrencyCode = currencyCode,
                IsShippingTaxable = !isTaxExempt && isDeliveryTaxable,
                ShippingTaxRate = isTaxExempt ? 0m : deliveryTaxRate,
                IsTaxExempt = isTaxExempt,
                RoundingMode = roundingMode,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
                HomeTaxRate = homeTaxRate,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            });

        var calcResult = quote != null && isTaxAsQuoted
            ? QuoteTax.CalculateInvoice(quote, allLineItems, pricesIncludeTax, isShippingTaxable, shippingTaxRate, currencyService, Calculate)
            : Calculate(allLineItems, isShippingTaxable, shippingTaxRate);

        var postTaxDelta = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
        invoice.SubTotal = calcResult.SubTotal;
        invoice.Discount = calcResult.Discount;
        invoice.AdjustedSubTotal = calcResult.AdjustedSubTotal;
        invoice.PaymentFee = calcResult.PaymentFee > 0m ? calcResult.PaymentFee : null;
        invoice.Tax = isTaxExempt ? 0m : calcResult.Tax;
        invoice.Total = Math.Max(0m, currencyService.Round(calcResult.Total + postTaxDelta, currencyCode));

        InvoiceTaxShippingHelper.ReconcileOrderShippingCosts(
            orders,
            rawOrderShippings,
            calcResult.Shipping,
            currencyCode,
            currencyService);

        SetEffectiveShippingTaxRate(invoice, calcResult.EffectiveShippingTaxRate);
        SetInvoiceTaxMetadata(
            invoice,
            orchestrationResult.ProviderAlias,
            transactionId: orchestrationResult.ProviderResult?.TransactionId,
            isEstimated: orchestrationResult.IsEstimated,
            estimationReason: orchestrationResult.EstimationReason);
        if (quote != null && isTaxAsQuoted)
        {
            QuoteTax.SetReportedAmounts(invoice, quote, allLineItems, calcResult.Shipping);
        }
        else
        {
            SetInvoiceTaxLifecycleMetadata(invoice, shippingPricesIncludeTax);
        }

        if (quote != null && QuoteTax.DescribeProviderDifference(quote, invoice.CurrencySymbol, orchestrationResult, currencyService) is { } difference)
        {
            AddStaffNote(invoice, difference);
        }

        return null;
    }

    private static void ApplyProviderLineResultsToLineItems(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        if (lineResults.Count == 0)
        {
            return;
        }

        var taxableLineItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.PaymentFee)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var idMatch))
            {
                lineItem = idMatch;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var skuMatches)
                     && skuMatches.Count > 0)
            {
                lineItem = skuMatches.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            lineItem.TaxRate = lineResult.TaxRate;
            lineItem.IsTaxable = lineResult.IsTaxable;
        }
    }

    internal static void SetEffectiveShippingTaxRate(Invoice invoice, decimal? effectiveShippingTaxRate)
    {
        if (effectiveShippingTaxRate.HasValue)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = effectiveShippingTaxRate.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.EffectiveShippingTaxRate);
        }
    }

    internal static void AddStaffNote(Invoice invoice, string description) =>
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = description
        });

    internal static void SetInvoiceTaxMetadata(
        Invoice invoice,
        string? providerAlias,
        string? transactionId,
        bool isEstimated,
        string? estimationReason)
    {
        if (!string.IsNullOrWhiteSpace(providerAlias))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = providerAlias;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxProviderAlias);
        }

        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = transactionId;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxProviderTransactionId);
        }

        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxIsEstimated] = isEstimated;

        if (!string.IsNullOrWhiteSpace(estimationReason))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxEstimationReason] = estimationReason;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxEstimationReason);
        }
    }

    /// <summary>
    /// Gets the portion of shipping that should be taxed, excluding shipping from providers
    /// where rates already include tax (RatesIncludeTax = true).
    /// Handles both flat-rate/option-backed orders and dynamic carrier orders (ShippingOptionId == Guid.Empty).
    /// <paramref name="shippingTotal"/> is made of the costs from before a VAT adjustment, so those are subtracted too.
    /// </summary>
    private async Task<decimal> GetTaxableShippingTotalAsync(
        Invoice invoice,
        decimal shippingTotal,
        CancellationToken ct)
    {
        // If no orders or no shipping, return the original total
        if (invoice.Orders == null || !invoice.Orders.Any() || shippingTotal <= 0)
        {
            return shippingTotal;
        }

        var taxInclusiveShipping = 0m;
        var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        async Task<bool> DoesProviderIncludeTaxAsync(string providerKey)
        {
            if (providerRatesIncludeTaxCache.TryGetValue(providerKey, out var cached))
            {
                return cached;
            }

            var provider = await shippingProviderManager.GetProviderAsync(providerKey, requireEnabled: false, ct);
            var includesTax = provider?.Metadata.RatesIncludeTax == true;
            providerRatesIncludeTaxCache[providerKey] = includesTax;
            return includesTax;
        }

        // Check flat-rate / option-backed orders
        var shippingOptionIds = invoice.Orders
            .Where(o => o.ShippingOptionId != Guid.Empty)
            .Select(o => o.ShippingOptionId)
            .Distinct()
            .ToList();

        foreach (var shippingOptionId in shippingOptionIds)
        {
            var shippingOption = await shippingService.GetShippingOptionByIdAsync(shippingOptionId, ct);
            var providerKey = shippingOption?.ProviderKey;
            if (string.IsNullOrWhiteSpace(providerKey))
            {
                providerKey = invoice.Orders
                    .FirstOrDefault(o => o.ShippingOptionId == shippingOptionId && !string.IsNullOrWhiteSpace(o.ShippingProviderKey))
                    ?.ShippingProviderKey;
            }

            if (string.IsNullOrWhiteSpace(providerKey))
            {
                continue;
            }

            if (await DoesProviderIncludeTaxAsync(providerKey))
            {
                taxInclusiveShipping += invoice.Orders
                    .Where(o => o.ShippingOptionId == shippingOptionId)
                    .Sum(o => InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(o));
            }
        }

        // Check dynamic carrier orders (ShippingOptionId == Guid.Empty, provider stored in ShippingProviderKey)
        var dynamicProviderKeys = invoice.Orders
            .Where(o => o.ShippingOptionId == Guid.Empty && !string.IsNullOrWhiteSpace(o.ShippingProviderKey))
            .Select(o => o.ShippingProviderKey!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var providerKey in dynamicProviderKeys)
        {
            if (await DoesProviderIncludeTaxAsync(providerKey))
            {
                taxInclusiveShipping += invoice.Orders
                    .Where(o => o.ShippingOptionId == Guid.Empty &&
                                string.Equals(o.ShippingProviderKey, providerKey, StringComparison.OrdinalIgnoreCase))
                    .Sum(o => InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(o));
            }
        }

        // Return only the taxable portion
        return Math.Max(0, shippingTotal - taxInclusiveShipping);
    }

    private void ApplyPricingRateToStoreAmounts(Invoice invoice, IReadOnlyCollection<Order> orders)
    {
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) || string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode))
        {
            return;
        }

        if (string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            invoice.SubTotalInStoreCurrency = null;
            invoice.DiscountInStoreCurrency = null;
            invoice.TaxInStoreCurrency = null;
            invoice.PaymentFeeInStoreCurrency = null;
            invoice.TotalInStoreCurrency = null;

            foreach (var order in orders)
            {
                order.ShippingCostInStoreCurrency = null;
                order.DeliveryDateSurchargeInStoreCurrency = null;

                foreach (var lineItem in order.LineItems ?? [])
                {
                    lineItem.AmountInStoreCurrency = null;
                    lineItem.CostInStoreCurrency = null;
                    lineItem.OriginalAmountInStoreCurrency = null;
                }
            }

            return;
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return;
        }

        var rate = invoice.PricingExchangeRate.Value;
        var storeCurrency = invoice.StoreCurrencyCode;

        foreach (var order in orders)
        {
            order.ShippingCostInStoreCurrency = currencyService.Round(order.ShippingCost * rate, storeCurrency);
            if (order.DeliveryDateSurcharge.HasValue)
            {
                order.DeliveryDateSurchargeInStoreCurrency = currencyService.Round(order.DeliveryDateSurcharge.Value * rate, storeCurrency);
            }

            foreach (var lineItem in order.LineItems ?? [])
            {
                lineItem.AmountInStoreCurrency = currencyService.Round(lineItem.Amount * rate, storeCurrency);

                if (lineItem.Cost > 0)
                {
                    lineItem.CostInStoreCurrency = currencyService.Round(lineItem.Cost * rate, storeCurrency);
                }
                else
                {
                    lineItem.CostInStoreCurrency = null;
                }

                if (lineItem.OriginalAmount.HasValue)
                {
                    lineItem.OriginalAmountInStoreCurrency = currencyService.Round(lineItem.OriginalAmount.Value * rate, storeCurrency);
                }
            }
        }

        invoice.SubTotalInStoreCurrency = currencyService.Round(invoice.SubTotal * rate, storeCurrency);
        invoice.DiscountInStoreCurrency = currencyService.Round(invoice.Discount * rate, storeCurrency);
        invoice.TaxInStoreCurrency = currencyService.Round(invoice.Tax * rate, storeCurrency);
        invoice.PaymentFeeInStoreCurrency = invoice.PaymentFee.HasValue
            ? currencyService.Round(invoice.PaymentFee.Value * rate, storeCurrency)
            : null;
        invoice.TotalInStoreCurrency = currencyService.Round(invoice.Total * rate, storeCurrency);
    }

    /// <summary>
    /// Called before an order changes, so that the subscriptions and tax that follow from it can rely on the settings.
    /// </summary>
    private Task EnsureStoreSettingsReadableAsync(Guid? storeId, CancellationToken cancellationToken) =>
        _storeSettingsService.EnsureReadableAsync(storeContext, storeId, multiStoreService, cancellationToken);

    private async Task<MerchelloStoreRuntimeSettings?> GetEffectiveRuntimeSettingsAsync(CancellationToken ct = default)
    {
        if (_storeSettingsService == null)
        {
            return null;
        }

        return await _storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private async Task<Address?> ResolveOriginWarehouseAddressAsync(
        Guid? warehouseId,
        MerchelloSettings effectiveSettings,
        MerchelloDbContext? db,
        CancellationToken ct,
        bool fallbackToDefaultCountry = true)
    {
        if (warehouseId.HasValue && warehouseId.Value != Guid.Empty)
        {
            if (db != null)
            {
                var warehouse = await db.Warehouses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId.Value, ct);
                if (!string.IsNullOrWhiteSpace(warehouse?.Address?.CountryCode))
                {
                    return warehouse.Address;
                }
            }
            else if (warehouseService != null)
            {
                var warehouse = await warehouseService.GetWarehouseByIdAsync(warehouseId.Value, ct);
                if (!string.IsNullOrWhiteSpace(warehouse?.Address?.CountryCode))
                {
                    return warehouse.Address;
                }
            }
        }

        if (db != null)
        {
            var firstWarehouse = await db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(firstWarehouse?.Address?.CountryCode))
            {
                return firstWarehouse.Address;
            }
        }
        else if (warehouseService != null)
        {
            var warehouses = await warehouseService.GetWarehouses(ct);
            var firstWarehouse = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWarehouse?.Address != null)
            {
                return firstWarehouse.Address;
            }
        }

        if (fallbackToDefaultCountry && !string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry))
        {
            return new Address { CountryCode = effectiveSettings.DefaultShippingCountry };
        }

        return null;
    }

    private static Dictionary<string, string>? ExtractTaxProviderExtendedData(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(TaxLifecycleExtendedDataKeys.TaxJarExemptionType, out var raw))
        {
            return null;
        }

        var value = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TaxLifecycleExtendedDataKeys.TaxJarExemptionType] = value.Trim()
        };
    }

    internal static void SetInvoiceTaxLifecycleMetadata(
        Invoice invoice,
        bool shippingPricesIncludeTax,
        decimal? providerTotalTax = null,
        decimal? providerShippingTax = null,
        decimal? providerNetShipping = null,
        decimal? providerCoveredTotal = null)
    {
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = shippingPricesIncludeTax;

        if (providerTotalTax.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderTotalTax] = providerTotalTax.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderTotalTax);
        }

        if (providerShippingTax.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderShippingTax] = providerShippingTax.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderShippingTax);
        }

        if (providerNetShipping.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderNetShipping] = providerNetShipping.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderNetShipping);
        }

        if (providerCoveredTotal.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderCoveredTotal] = providerCoveredTotal.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderCoveredTotal);
        }
    }

    /// <summary>
    /// Converts an amount from store currency to presentment currency.
    /// Used during invoice creation to convert basket amounts (stored in store currency)
    /// to the customer's selected display currency.
    /// </summary>
    /// <param name="storeCurrencyAmount">Amount in store currency (e.g., USD)</param>
    /// <param name="pricingQuote">Exchange rate quote (presentment → store), or null if same currency</param>
    /// <param name="presentmentCurrency">Target currency code (e.g., "GBP")</param>
    /// <returns>Amount converted to presentment currency with proper rounding</returns>
    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken ct = default)
    {
        if (_storeSettingsService != null)
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode;
            }
        }

        return _settings.StoreCurrencyCode;
    }

    private decimal ConvertPresentmentToStoreCurrency(Invoice invoice, decimal presentmentAmount, string effectiveStoreCurrency)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveStoreCurrency
            : invoice.StoreCurrencyCode;

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.Equals(invoice.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase) ||
            !invoice.PricingExchangeRate.HasValue ||
            invoice.PricingExchangeRate.Value <= 0m)
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        return currencyService.Round(presentmentAmount * invoice.PricingExchangeRate.Value, storeCurrency);
    }

    /// <summary>The price of an add-on in the currency of the invoice. The add-on of a quote has the price staff typed.</summary>
    private decimal GetAddonPrice(LineItem addon, ExchangeRateQuote? pricingQuote, string presentmentCurrency) =>
        DisplayCurrencyExtensions.HasMatchingPresentmentOverride(addon, presentmentCurrency)
            ? currencyService.Round(addon.PresentmentUnitPriceOverride!.Value, presentmentCurrency)
            : ConvertToPresentmentCurrency(addon.Amount, pricingQuote, presentmentCurrency);

    private decimal ConvertToPresentmentCurrency(
        decimal storeCurrencyAmount,
        ExchangeRateQuote? pricingQuote,
        string presentmentCurrency)
    {
        // If no quote (same currency), no conversion needed
        if (pricingQuote == null || pricingQuote.Rate <= 0m)
            return storeCurrencyAmount;

        // Delegate to centralized method in ICurrencyService
        return currencyService.ConvertToPresentmentCurrency(storeCurrencyAmount, pricingQuote.Rate, presentmentCurrency);
    }

    internal static ShippingServiceCategory? InferServiceCategory(ShippingOptionInfo? option)
    {
        if (option == null) return null;

        // IsNextDay explicitly set (flat-rate or dynamic)
        if (option.IsNextDay) return ShippingServiceCategory.Overnight;

        // No delivery time data configured
        if (option.DaysFrom <= 0) return null;

        return option.DaysFrom switch
        {
            <= 1 => ShippingServiceCategory.Overnight,
            <= 3 => ShippingServiceCategory.Express,
            <= 7 => ShippingServiceCategory.Standard,
            _ => ShippingServiceCategory.Economy
        };
    }


    /// <inheritdoc />
    public async Task<OperationResult<CreateManualOrderResultDto>> CreateManualOrderAsync(
        CreateManualOrderDto request,
        Guid? authorId,
        string? authorName,
        CancellationToken cancellationToken = default)
    {
        var manualRuntimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var invoiceNumberPrefix = manualRuntimeSettings?.Merchello.InvoiceNumberPrefix ?? _settings.InvoiceNumberPrefix;
        var invoiceNumberTemplate = manualRuntimeSettings?.Merchello.InvoiceNumberTemplate ?? _settings.InvoiceNumberTemplate;

        // Validate billing email exists
        var billingEmail = request.BillingAddress.Email;
        if (string.IsNullOrWhiteSpace(billingEmail))
        {
            return OperationResult<CreateManualOrderResultDto>.Fail("Billing email is required to create a manual order.");
        }

        // Get or create customer from billing email (outside scope to avoid nesting)
        var billingAddress = MapDtoToAddress(request.BillingAddress);
        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = billingEmail,
            BillingAddress = billingAddress,
            IsFromAccountHolder = false,
            UpdateMarketingPreference = false
        }, cancellationToken);

        // The database may have matched the record of somebody else, with almost the same address: its terms are not used.
        var isRecordOfBuyer = EmailAddressMatch.IsSame(customer.Email, billingEmail);

        // Use shipping address if provided, otherwise use billing address
        var shippingAddress = request.ShippingAddress != null
            ? MapDtoToAddress(request.ShippingAddress)
            : CloneAddress(billingAddress);

        // Resolve applicable geographic tax rates via ITaxService outside the write scope
        var applicableTaxRates = new Dictionary<Guid, decimal>();
        if (request.CustomItems.Any() &&
            taxService != null &&
            !string.IsNullOrWhiteSpace(shippingAddress.CountryCode))
        {
            var distinctTaxGroupIds = request.CustomItems
                .Where(c => c.TaxGroupId.HasValue)
                .Select(c => c.TaxGroupId!.Value)
                .Distinct()
                .ToList();

            foreach (var taxGroupId in distinctTaxGroupIds)
            {
                applicableTaxRates[taxGroupId] = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    shippingAddress.CountryCode,
                    shippingAddress.CountyState?.RegionCode,
                    cancellationToken);
            }
        }

        Invoice? createdInvoice = null;
        List<Order> createdOrders = [];

        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);
        var manualPricesIncludeTax = manualRuntimeSettings?.Merchello.PricesIncludeTax ?? _settings.PricesIncludeTax;

        // Pre-fetch tax groups, warehouse, shipping option, and compute authoritative totals/taxes OUTSIDE
        // both the write EFCoreScope and invoiceNumberLock so external tax HTTP calls and nested scopes
        // never hold DB write locks or serialize invoice number generation.
        Dictionary<Guid, decimal> existingTaxGroups = [];
        List<ManualOrderGroup> orderGroups = [];
        List<Order> precomputedDraftOrders = [];
        Invoice? precomputedDraftInvoice = null;

        if (request.CustomItems.Any())
        {
            var taxGroupIds = request.CustomItems
                .Where(c => c.TaxGroupId.HasValue)
                .Select(c => c.TaxGroupId!.Value)
                .Distinct()
                .ToList();

            var manualStoreIdForFallback = storeContext?.CurrentStoreId ?? storeContext?.GetStampStoreId();
            string? planProblem;
            using (var prepScope = efCoreScopeProvider.CreateScope())
            {
                (existingTaxGroups, orderGroups, planProblem) = await prepScope.ExecuteWithContextAsync(async db =>
                {
                    var groups = taxGroupIds.Count > 0
                        ? await db.TaxGroups
                            .AsNoTracking()
                            .Where(tg => taxGroupIds.Contains(tg.Id))
                            .ToDictionaryAsync(tg => tg.Id, tg => tg.TaxPercentage, cancellationToken)
                        : [];

                    var wh = await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseAsync(
                        db,
                        manualStoreIdForFallback,
                        manualRuntimeSettings?.DefaultWarehouseId,
                        requireShippingOptions: true,
                        cancellationToken)
                        ?? await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseAsync(
                            db,
                            manualStoreIdForFallback,
                            manualRuntimeSettings?.DefaultWarehouseId,
                            requireShippingOptions: false,
                            cancellationToken);

                    var (plan, problem) = await ManualOrderPlan.CreateAsync(
                        db,
                        request.CustomItems,
                        wh,
                        shippingAddress,
                        shippingCostResolver,
                        amount => currencyService.Round(amount, effectiveStoreCurrency),
                        cancellationToken);
                    return (groups, plan, problem);
                });
                prepScope.Complete();
            }

            if (planProblem != null)
            {
                return OperationResult<CreateManualOrderResultDto>.Fail(planProblem);
            }

            var draftInvoice = invoiceFactory.CreateManual(
                // A tax provider keeps one document for every number, so two orders may not share one
                invoiceNumber: $"MANUAL-{Guid.NewGuid():N}",
                customer.Id,
                CloneAddress(billingAddress),
                CloneAddress(shippingAddress),
                effectiveStoreCurrency,
                subTotal: 0m,
                tax: 0m,
                total: 0m,
                authorName: authorName,
                authorId: authorId,
                hasAccountTerms: isRecordOfBuyer && customer.HasAccountTerms,
                paymentTermsDays: isRecordOfBuyer ? customer.PaymentTermsDays : null);
            draftInvoice.PricesIncludeTax = manualPricesIncludeTax;

            if (isRecordOfBuyer && customer.TaxExempt)
            {
                draftInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
                if (!string.IsNullOrWhiteSpace(customer.TaxExemptionNumber))
                {
                    draftInvoice.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber] = customer.TaxExemptionNumber.Trim();
                }
            }

            foreach (var group in orderGroups)
            {
                var draftOrder = orderFactory.Create(
                    draftInvoice.Id,
                    group.WarehouseId,
                    group.ShippingOptionId,
                    shippingCost: group.ShippingCost);
                draftOrder.Invoice = draftInvoice;
                draftOrder.LineItems = [];
                precomputedDraftOrders.Add(draftOrder);

                foreach (var customItem in group.Items)
                {
                    Guid? resolvedTaxGroupId = customItem.TaxGroupId.HasValue && existingTaxGroups.ContainsKey(customItem.TaxGroupId.Value)
                        ? customItem.TaxGroupId.Value
                        : null;
                    var isTaxable = resolvedTaxGroupId.HasValue;
                    var taxRate = 0m;
                    if (resolvedTaxGroupId.HasValue)
                    {
                        taxRate = applicableTaxRates.TryGetValue(resolvedTaxGroupId.Value, out var geoRate)
                            ? geoRate
                            : existingTaxGroups[resolvedTaxGroupId.Value];
                    }

                    var lineItem = LineItemFactory.CreateCustomLineItem(
                        orderId: draftOrder.Id,
                        name: customItem.Name,
                        sku: customItem.Sku,
                        amount: customItem.Price,
                        cost: customItem.Cost,
                        quantity: customItem.Quantity,
                        isTaxable: isTaxable,
                        taxRate: taxRate,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.IsPhysicalProduct] = customItem.IsPhysicalProduct
                        },
                        taxGroupId: resolvedTaxGroupId);
                    lineItem.Order = draftOrder;
                    draftOrder.LineItems.Add(lineItem);

                    var addonLineItems = CreateCustomAddonLineItems(
                        draftOrder.Id,
                        lineItem.Sku ?? string.Empty,
                        lineItem.Id,
                        customItem,
                        lineItem.IsTaxable,
                        lineItem.TaxRate,
                        resolvedTaxGroupId);
                    foreach (var addonLineItem in addonLineItems)
                    {
                        addonLineItem.Order = draftOrder;
                        draftOrder.LineItems.Add(addonLineItem);
                    }
                }

            }

            draftInvoice.Orders = precomputedDraftOrders;

            // Authoritatively calculate totals & taxes OUTSIDE any write EFCoreScope and OUTSIDE invoiceNumberLock
            var recalcError = await RecalculateInvoiceTotalsAsync(
                draftInvoice,
                precomputedDraftOrders,
                cancellationToken,
                db: null,
                skipExternalTaxProvider: false,
                preloadedOriginAddress: orderGroups[0].WarehouseAddress);
            if (!string.IsNullOrWhiteSpace(recalcError))
            {
                return OperationResult<CreateManualOrderResultDto>.Fail(recalcError);
            }

            ApplyPricingRateToStoreAmounts(draftInvoice, precomputedDraftOrders);
            precomputedDraftInvoice = draftInvoice;
        }

        OperationResult<CreateManualOrderResultDto> result = OperationResult<CreateManualOrderResultDto>.Fail(
            "Unable to generate a unique invoice number due to concurrent updates. Please try again.");

        // Handlers may read or write anything, so they run before the invoice number lock and the write transaction
        var expectedInvoiceNumber = await GetExpectedInvoiceNumberAsync(invoiceNumberPrefix, invoiceNumberTemplate, cancellationToken);
        List<Order> manualOrders = [];
        var currencyCode = effectiveStoreCurrency;

        var invoice = invoiceFactory.CreateManual(
            expectedInvoiceNumber,
            customer.Id,
            CloneAddress(billingAddress),
            CloneAddress(shippingAddress),
            currencyCode,
            subTotal: precomputedDraftInvoice?.SubTotal ?? 0m,
            tax: precomputedDraftInvoice?.Tax ?? 0m,
            total: precomputedDraftInvoice?.Total ?? 0m,
            authorName: authorName,
            authorId: authorId,
            hasAccountTerms: isRecordOfBuyer && customer.HasAccountTerms,
            paymentTermsDays: isRecordOfBuyer ? customer.PaymentTermsDays : null);
        invoice.PricesIncludeTax = manualPricesIncludeTax;
        OrderPlacedWithoutAccount.MarkIfNeeded(invoice, customer, placedByAccountHolder: false, matchedByEmail: billingEmail);

        if (isRecordOfBuyer && customer.TaxExempt)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
            if (!string.IsNullOrWhiteSpace(customer.TaxExemptionNumber))
            {
                invoice.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber] = customer.TaxExemptionNumber.Trim();
            }
        }

        if (precomputedDraftInvoice != null)
        {
            invoice.SubTotal = precomputedDraftInvoice.SubTotal;
            invoice.Discount = precomputedDraftInvoice.Discount;
            invoice.AdjustedSubTotal = precomputedDraftInvoice.AdjustedSubTotal;
            invoice.PaymentFee = precomputedDraftInvoice.PaymentFee;
            invoice.Tax = precomputedDraftInvoice.Tax;
            invoice.Total = precomputedDraftInvoice.Total;
            invoice.SubTotalInStoreCurrency = precomputedDraftInvoice.SubTotalInStoreCurrency;
            invoice.DiscountInStoreCurrency = precomputedDraftInvoice.DiscountInStoreCurrency;
            invoice.TaxInStoreCurrency = precomputedDraftInvoice.TaxInStoreCurrency;
            invoice.PaymentFeeInStoreCurrency = precomputedDraftInvoice.PaymentFeeInStoreCurrency;
            invoice.TotalInStoreCurrency = precomputedDraftInvoice.TotalInStoreCurrency;

            foreach (var kv in precomputedDraftInvoice.ExtendedData)
            {
                invoice.ExtendedData[kv.Key] = kv.Value;
            }

            foreach (var (group, precomputedDraftOrder) in orderGroups.Zip(precomputedDraftOrders))
            {
                var order = orderFactory.Create(
                    invoice.Id,
                    group.WarehouseId,
                    group.ShippingOptionId,
                    shippingCost: precomputedDraftOrder.ShippingCost);
                order.ShippingProviderKey = group.ShippingProviderKey;
                order.ShippingServiceName = group.ShippingServiceName;
                order.ShippingCostInStoreCurrency = precomputedDraftOrder.ShippingCostInStoreCurrency;
                foreach (var kv in precomputedDraftOrder.ExtendedData)
                {
                    order.ExtendedData[kv.Key] = kv.Value;
                }
                order.Invoice = invoice;
                order.LineItems = [];

                // Reconstruct fresh line item entities for this attempt while copying authoritative tax fields
                var draftLines = precomputedDraftOrder.LineItems?.ToList() ?? [];
                var draftLineIndex = 0;

                foreach (var customItem in group.Items)
                {
                    Guid? resolvedTaxGroupId = customItem.TaxGroupId.HasValue && existingTaxGroups.ContainsKey(customItem.TaxGroupId.Value)
                        ? customItem.TaxGroupId.Value
                        : null;
                    var draftLine = draftLineIndex < draftLines.Count ? draftLines[draftLineIndex++] : null;
                    var isTaxable = draftLine?.IsTaxable ?? resolvedTaxGroupId.HasValue;
                    var taxRate = draftLine?.TaxRate ?? 0m;

                    var lineItem = LineItemFactory.CreateCustomLineItem(
                        orderId: order.Id,
                        name: customItem.Name,
                        sku: customItem.Sku,
                        amount: customItem.Price,
                        cost: customItem.Cost,
                        quantity: customItem.Quantity,
                        isTaxable: isTaxable,
                        taxRate: taxRate,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.IsPhysicalProduct] = customItem.IsPhysicalProduct
                        },
                        taxGroupId: resolvedTaxGroupId);
                    lineItem.AmountInStoreCurrency = draftLine?.AmountInStoreCurrency;
                    lineItem.CostInStoreCurrency = draftLine?.CostInStoreCurrency;
                    lineItem.Order = order;

                    order.LineItems.Add(lineItem);

                    var addonLineItems = CreateCustomAddonLineItems(
                        order.Id,
                        lineItem.Sku ?? string.Empty,
                        lineItem.Id,
                        customItem,
                        lineItem.IsTaxable,
                        lineItem.TaxRate,
                        resolvedTaxGroupId);
                    foreach (var addonLineItem in addonLineItems)
                    {
                        var draftAddon = draftLineIndex < draftLines.Count ? draftLines[draftLineIndex++] : null;
                        if (draftAddon != null)
                        {
                            addonLineItem.IsTaxable = draftAddon.IsTaxable;
                            addonLineItem.TaxRate = draftAddon.TaxRate;
                            addonLineItem.AmountInStoreCurrency = draftAddon.AmountInStoreCurrency;
                            addonLineItem.CostInStoreCurrency = draftAddon.CostInStoreCurrency;
                        }

                        addonLineItem.Order = order;
                        order.LineItems.Add(addonLineItem);
                    }
                }

                manualOrders.Add(order);
            }

            invoice.Orders = manualOrders;
        }
        else
        {
            // No custom items - create invoice without orders
            // Orders will be created when products are added via the edit modal
            invoice.Orders = [];
        }

        // Stamp active StoreId onto invoice and child orders before validation notifications
        // so handlers see the true StoreId on non-default stores (null on unpersisted default store).
        var manualStoreId = storeContext?.GetStampStoreId();
        invoice.StoreId ??= manualStoreId;
        foreach (var o in manualOrders)
        {
            o.StoreId ??= invoice.StoreId;
        }

        var invoiceSavingNotification = new InvoiceSavingNotification(invoice);
        if (await notificationPublisher.PublishCancelableAsync(invoiceSavingNotification, cancellationToken))
        {
            return OperationResult<CreateManualOrderResultDto>.Fail(
                $"Invoice creation cancelled: {invoiceSavingNotification.CancelReason ?? "Cancelled by handler"}");
        }

        foreach (var order in manualOrders)
        {
            var orderCreatingNotification = new OrderCreatingNotification(order);
            if (await notificationPublisher.PublishCancelableAsync(orderCreatingNotification, cancellationToken))
            {
                return OperationResult<CreateManualOrderResultDto>.Fail(
                    $"Order creation cancelled: {orderCreatingNotification.CancelReason ?? "Cancelled by handler"}");
            }

            var orderSavingNotification = new OrderSavingNotification(order);
            if (await notificationPublisher.PublishCancelableAsync(orderSavingNotification, cancellationToken))
            {
                return OperationResult<CreateManualOrderResultDto>.Fail(
                    $"Order save cancelled: {orderSavingNotification.CancelReason ?? "Cancelled by handler"}");
            }
        }

        invoice.StoreId ??= manualStoreId;
        foreach (var o in manualOrders)
        {
            o.StoreId ??= invoice.StoreId;
        }

        var invoiceNumberLock = GetInvoiceNumberLock(invoiceNumberPrefix);
        await invoiceNumberLock.WaitAsync(cancellationToken);
        try
        {
            var hasOwnNumber = invoice.InvoiceNumber != expectedInvoiceNumber;
            for (var attempt = 0; attempt < MaxInvoiceNumberRetryAttempts; attempt++)
            {
                using var scope = efCoreScopeProvider.CreateScope();
                try
                {
                    Invoice? attemptInvoice = null;

                    result = await scope.ExecuteWriteWithContextAsync<OperationResult<CreateManualOrderResultDto>>(async db =>
                    {
                        // Generate next invoice number using configured generator/template (unique index prevents duplicates).
                        // A number that a handler chose is kept, unless it is taken.
                        if (!hasOwnNumber)
                        {
                            invoice.InvoiceNumber = await GenerateNextInvoiceNumberAsync(
                                db,
                                invoiceNumberPrefix,
                                invoiceNumberTemplate,
                                cancellationToken);
                        }

                        db.Invoices.Add(invoice);
                        await db.SaveChangesAsync(cancellationToken);

                        attemptInvoice = invoice;
                        return OperationResult<CreateManualOrderResultDto>.Ok(new CreateManualOrderResultDto
                        {
                            IsSuccessful = true,
                            InvoiceId = invoice.Id,
                            InvoiceNumber = invoice.InvoiceNumber
                        });
                    });

                    if (result.Success && attemptInvoice != null)
                    {
                        scope.Complete();
                        createdInvoice = attemptInvoice;
                        createdOrders = manualOrders;
                    }

                    break;
                }
                catch (DbUpdateException ex) when (IsInvoiceNumberUniqueViolation(ex))
                {
                    logger.LogWarning(
                        ex,
                        "Manual order InvoiceNumber unique constraint collision for prefix '{Prefix}' (attempt {Attempt}/{MaxAttempts}). Retrying on a fresh scope.",
                        invoiceNumberPrefix,
                        attempt + 1,
                        MaxInvoiceNumberRetryAttempts);
                    hasOwnNumber = false;

                    if (attempt == MaxInvoiceNumberRetryAttempts - 1)
                    {
                        result = OperationResult<CreateManualOrderResultDto>.Fail(
                            "Unable to generate a unique invoice number due to concurrent updates. Please try again.");
                    }
                }
                catch (Exception ex) when (
                    createdInvoice == null && attempt < MaxInvoiceNumberRetryAttempts - 1 && TransientDatabaseRetry.IsSqlServerDeadlock(ex))
                {
                    logger.LogWarning(
                        ex,
                        "Creating a manual order lost to another write (attempt {Attempt}/{MaxAttempts}). Retrying on a fresh scope.",
                        attempt + 1,
                        MaxInvoiceNumberRetryAttempts);
                }
            }
        }
        finally
        {
            invoiceNumberLock.Release();
        }

        if (result.Success && createdInvoice != null)
        {
            try
            {
                await notificationPublisher.PublishAsync(new InvoiceSavedNotification(createdInvoice), cancellationToken);

                foreach (var order in createdOrders)
                {
                    await notificationPublisher.PublishAsync(new OrderCreatedNotification(order), cancellationToken);
                    await notificationPublisher.PublishAsync(new OrderSavedNotification(order), cancellationToken);
                }

                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        createdInvoice,
                        AggregateChangeType.Created,
                        AggregateChangeSource.Invoice,
                        createdInvoice),
                    cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Error publishing post-save notifications for manual invoice {InvoiceId}. Invoice was saved successfully.",
                    createdInvoice.Id);
            }
        }

        return result;
    }

    private async Task<string> GetInvoiceNumberPrefixAsync(CancellationToken cancellationToken)
    {
        if (_storeSettingsService == null)
        {
            return _settings.InvoiceNumberPrefix;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        return runtime.Merchello.InvoiceNumberPrefix;
    }

    private static List<CustomItemAddonDto> GetValidCustomItemAddons(AddCustomItemDto customItem)
    {
        return (customItem.Addons ?? [])
            .Where(addon =>
                !string.IsNullOrWhiteSpace(addon.Key) &&
                !string.IsNullOrWhiteSpace(addon.Value))
            .ToList();
    }

    private static List<LineItem> CreateCustomAddonLineItems(
        Guid orderId,
        string parentSku,
        Guid parentLineItemId,
        AddCustomItemDto customItem,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId = null)
    {
        var safeParentSku = string.IsNullOrWhiteSpace(parentSku)
            ? $"CUSTOM-{Guid.NewGuid():N}"[..20]
            : parentSku.Trim();
        var addons = GetValidCustomItemAddons(customItem);
        if (!addons.Any())
        {
            return [];
        }

        List<LineItem> lineItems = [];
        for (var i = 0; i < addons.Count; i++)
        {
            var addon = addons[i];
            var addonName = $"{addon.Key.Trim()}: {addon.Value.Trim()}";
            var addonSku = BuildCustomAddonSku(safeParentSku, addon, i);

            var addonLineItem = LineItemFactory.CreateAddonForOrderEdit(
                orderId: orderId,
                parentSku: safeParentSku,
                parentLineItemId: parentLineItemId,
                name: addonName,
                sku: addonSku,
                priceAdjustment: addon.PriceAdjustment,
                quantity: customItem.Quantity,
                isTaxable: isTaxable,
                taxRate: taxRate,
                extendedData: new Dictionary<string, object>
                {
                    ["CustomAddonKey"] = addon.Key.Trim(),
                    ["CustomAddonValue"] = addon.Value.Trim(),
                    ["CostAdjustment"] = addon.CostAdjustment,
                    ["SkuSuffix"] = addon.SkuSuffix?.Trim() ?? string.Empty,
                    ["IsAddon"] = true
                },
                taxGroupId: taxGroupId);
            addonLineItem.Cost = addon.CostAdjustment;

            lineItems.Add(addonLineItem);
        }

        return lineItems;
    }

    private static string BuildCustomAddonSku(string parentSku, CustomItemAddonDto addon, int index)
    {
        var suffix = addon.SkuSuffix?.Trim();
        if (!string.IsNullOrWhiteSpace(suffix))
        {
            return $"{parentSku}-{suffix}";
        }

        return $"{parentSku}-ADDON-{index + 1}";
    }

    private Address MapDtoToAddress(AddressDto dto)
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

    private Address CloneAddress(Address source)
    {
        var clone = addressFactory.CreateAddress(
            source.Name,
            source.AddressOne,
            source.AddressTwo,
            source.TownCity,
            source.PostalCode,
            source.CountryCode,
            source.CountyState?.Name,
            source.CountyState?.RegionCode,
            source.Company,
            source.Phone,
            source.Email);
        clone.Country = source.Country;
        return clone;
    }




    // ============================================
    // Promotional Discount Methods
    // ============================================

    /// <inheritdoc />
    public async Task<CrudResult<Invoice>> ApplyPromotionalDiscountAsync(
        ApplyPromotionalDiscountParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Invoice>();
        var canBePaidByEdit = false;

        if (discountEngine == null)
        {
            result.AddErrorMessage("Discount engine is not configured.");
            return result;
        }

        // Enforce invoice store scope and resolve the invoice's owning store BEFORE loading discount/store settings (S07-01)
        var (invoiceFound, invoiceStoreId, storeScopeTarget) = await ResolveInvoiceStoreScopeTargetAsync(
            parameters.InvoiceId,
            cancellationToken);
        if (!invoiceFound)
        {
            result.AddErrorMessage("Invoice not found");
            return result;
        }

        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        // Get the discount with all rules (evaluated inside the invoice's resolved store scope)
        var discount = await discountService.GetByIdAsync(parameters.DiscountId, cancellationToken);
        if (discount == null)
        {
            result.AddErrorMessage("Discount not found");
            return result;
        }

        // Defense-in-depth cross-store discount ownership validation
        // (an invoice without a store belongs to the default store)
        var owningStoreId = invoiceStoreId
            ?? storeScopeTarget?.StoreId
            ?? (storeContext is { IsDefaultStore: true } ? storeContext.CurrentStoreId : null);
        if (discount.StoreId.HasValue &&
            discount.StoreId.Value != Guid.Empty &&
            discount.StoreId != owningStoreId)
        {
            result.AddErrorMessage("Discount does not belong to this invoice's store");
            return result;
        }

        // Validate discount status and active schedule
        var now = DateTime.UtcNow;
        if (discount.Status != DiscountStatus.Active)
        {
            result.AddErrorMessage($"Discount '{discount.Name}' is not active (status: {discount.Status})");
            return result;
        }

        if (discount.StartsAt > now)
        {
            result.AddErrorMessage($"Discount '{discount.Name}' is not active yet");
            return result;
        }

        if (discount.EndsAt.HasValue && discount.EndsAt.Value < now)
        {
            result.AddErrorMessage($"Discount '{discount.Name}' has expired");
            return result;
        }

        // Check total usage limits up front
        if (discount.TotalUsageLimit.HasValue)
        {
            var currentUsageCount = await discountService.GetUsageCountAsync(discount.Id, cancellationToken);
            if (currentUsageCount >= discount.TotalUsageLimit.Value)
            {
                result.AddErrorMessage($"Discount '{discount.Name}' has reached its usage limit");
                return result;
            }
        }

        var applyRuntimeSettings = await GetEffectiveRuntimeSettingsAsync(cancellationToken);
        var effectiveStoreCurrency = applyRuntimeSettings?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode;
        var discountSelectionMode = applyRuntimeSettings?.Merchello.DiscountSelectionMode ?? _settings.DiscountSelectionMode;

        await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            // Phase 1: Short read-only scope to load invoice, validate rules, and build discount context
            // without holding a write EFCoreScope or DiscountUsageLocks across external tax HTTP I/O.
            Invoice? previewInvoice = null;
            Dictionary<string, object> extendedDataBefore = [];
            Dictionary<Guid, Dictionary<string, object>> orderExtendedDataBefore = [];
            List<Order> previewOrders = [];
            List<LineItem> existingDiscountLineItems = [];
            DiscountContext? baseDiscountContext = null;
            Address? preloadedOriginAddress = null;
            string storeCurrency = effectiveStoreCurrency;
            string invoiceCurrency = effectiveStoreCurrency;
            var isMultiCurrency = false;
            var existingDiscountSku = $"PROMO-{discount.Id}";
            string? originalStateSignature = null;

            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                var readOk = await readScope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var invoice = await db.Invoices
                        .AsNoTracking()
                        .AsSplitQuery()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, cancellationToken);

                    if (invoice == null)
                    {
                        result.AddErrorMessage("Invoice not found");
                        return false;
                    }

                    if (invoice.IsCancelled)
                    {
                        result.AddErrorMessage("Cannot apply a discount to a cancelled invoice");
                        return false;
                    }

                    var orders = invoice.Orders?.ToList() ?? [];
                    var (canEdit, cannotEditReason) = CanEditInvoice(orders);
                    if (!canEdit)
                    {
                        result.AddErrorMessage(cannotEditReason ?? "Invoice cannot be edited");
                        return false;
                    }

                    if (orders.Count == 0)
                    {
                        result.AddErrorMessage("No order found to attach discount to");
                        return false;
                    }

                    storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
                        ? effectiveStoreCurrency
                        : invoice.StoreCurrencyCode;
                    invoiceCurrency = string.IsNullOrWhiteSpace(invoice.CurrencyCode)
                        ? storeCurrency
                        : invoice.CurrencyCode;
                    isMultiCurrency = !string.Equals(invoiceCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase);

                    if (isMultiCurrency && (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m))
                    {
                        result.AddErrorMessage("Cannot apply a promotional discount to a multi-currency invoice without a locked pricing exchange rate.");
                        return false;
                    }

                    existingDiscountLineItems = orders
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.LineItemType == LineItemType.Discount)
                        .ToList();

                    var alreadyApplied = existingDiscountLineItems.Any(li =>
                        TryGetDiscountId(li) == discount.Id ||
                        string.Equals(li.Sku, existingDiscountSku, StringComparison.OrdinalIgnoreCase));

                    if (alreadyApplied)
                    {
                        result.AddErrorMessage($"Discount '{discount.Name}' has already been applied to this invoice");
                        return false;
                    }

                    // Enforce combination rules against already-applied promotional discounts
                    var appliedDiscountIds = existingDiscountLineItems
                        .Select(TryGetDiscountId)
                        .Where(id => id.HasValue)
                        .Select(id => id!.Value)
                        .Distinct()
                        .ToList();

                    if (appliedDiscountIds.Count > 0)
                    {
                        var existingPromos = await db.Discounts
                            .AsNoTracking()
                            .Where(d => appliedDiscountIds.Contains(d.Id))
                            .ToListAsync(cancellationToken);
                        foreach (var existingPromo in existingPromos)
                        {
                            if (!discountEngine.CanCombine(discount, existingPromo))
                            {
                                result.AddErrorMessage($"Discount '{discount.Name}' cannot be combined with '{existingPromo.Name}'");
                                return false;
                            }
                        }
                    }

                    decimal ToStoreCurrencyRead(decimal presentmentAmount, decimal? storedStoreAmount = null) =>
                        storedStoreAmount ?? ConvertPresentmentToStoreCurrency(invoice, presentmentAmount, effectiveStoreCurrency);

                    baseDiscountContext = await BuildDiscountContextForInvoiceAsync(
                        db,
                        invoice,
                        orders,
                        storeCurrency,
                        appliedDiscountIds,
                        ToStoreCurrencyRead,
                        discountSelectionMode,
                        cancellationToken);

                    var originWarehouseId = orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId;
                    if (originWarehouseId.HasValue)
                    {
                        var originWarehouse = await db.Warehouses
                            .AsNoTracking()
                            .FirstOrDefaultAsync(w => w.Id == originWarehouseId.Value, cancellationToken);
                        preloadedOriginAddress = originWarehouse?.Address;
                    }

                    previewInvoice = invoice;
                    extendedDataBefore = new Dictionary<string, object>(invoice.ExtendedData);
                    orderExtendedDataBefore = orders.ToDictionary(o => o.Id, o => new Dictionary<string, object>(o.ExtendedData));
                    previewOrders = orders;
                    originalStateSignature = BuildInvoiceLineStateSignature(invoice, orders);
                    return true;
                });

                readScope.Complete();
                if (!readOk || previewInvoice == null || baseDiscountContext == null)
                {
                    return;
                }
            }

            // Phase 2: Calculate discount & authoritative taxes OUTSIDE any EFCoreScope and OUTSIDE DiscountUsageLocks.
            decimal ToStoreCurrency(decimal presentmentAmount, decimal? storedStoreAmount = null) =>
                storedStoreAmount ?? ConvertPresentmentToStoreCurrency(previewInvoice, presentmentAmount, effectiveStoreCurrency);

            decimal ToInvoiceCurrency(decimal storeAmount) =>
                !isMultiCurrency
                    ? currencyService.Round(storeAmount, invoiceCurrency)
                    : currencyService.ConvertToPresentmentCurrency(storeAmount, previewInvoice.PricingExchangeRate!.Value, invoiceCurrency);

            var validationResult = await discountEngine.ValidateDiscountAsync(discount, baseDiscountContext, cancellationToken);
            if (!validationResult.IsValid)
            {
                result.AddErrorMessage(validationResult.ErrorMessage ?? $"Discount '{discount.Name}' is not eligible for this invoice");
                return;
            }

            var (workingContext, remainingLineByIdStore, remainingSubTotalStore, remainingShippingStore) =
                CreateRemainingDiscountContextForInvoice(
                    baseDiscountContext,
                    previewOrders,
                    existingDiscountLineItems,
                    discount.Category,
                    storeCurrency,
                    ToStoreCurrency);

            var calculationResult = await discountEngine.CalculateAsync(discount, workingContext, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0m)
            {
                result.AddErrorMessage(calculationResult.ErrorMessage ?? $"Discount '{discount.Name}' does not apply to this invoice");
                return;
            }

            var displayName = !string.IsNullOrWhiteSpace(discount.Code)
                ? $"{discount.Name} ({discount.Code})"
                : discount.Name;

            var targetPreviewOrder = previewOrders[0];
            var lineItemsById = previewOrders
                .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, LineItem: li)))
                .ToDictionary(x => x.LineItem.Id);

            var plannedDiscountLineItems = new List<(Guid OrderId, LineItem LineItem)>();
            var totalInvoiceDiscount = 0m;

            if (calculationResult.DiscountedLineItems.Count > 0)
            {
                var lineIndex = 0;
                foreach (var discountedItem in calculationResult.DiscountedLineItems)
                {
                    if (discountedItem.TotalDiscount <= 0m)
                    {
                        continue;
                    }

                    var remainingStoreForLine = remainingLineByIdStore.GetValueOrDefault(discountedItem.LineItemId, discountedItem.TotalDiscount);
                    var cappedStoreDiscount = Math.Min(discountedItem.TotalDiscount, remainingStoreForLine);
                    if (cappedStoreDiscount <= 0m)
                    {
                        continue;
                    }

                    var itemDiscountInvoice = ToInvoiceCurrency(cappedStoreDiscount);
                    if (itemDiscountInvoice <= 0m)
                    {
                        continue;
                    }

                    Order attachOrder = targetPreviewOrder;
                    string? dependantSku = null;
                    Guid? parentLineItemId = null;

                    if (lineItemsById.TryGetValue(discountedItem.LineItemId, out var matched))
                    {
                        attachOrder = matched.Order;
                        dependantSku = matched.LineItem.Sku;
                        parentLineItemId = matched.LineItem.Id;
                        itemDiscountInvoice = matched.LineItem.FromContainerAmount(
                            itemDiscountInvoice, previewInvoice.PricesIncludeTax, currencyService, invoiceCurrency);
                        var remainingInvoiceCap = matched.LineItem.FromContainerAmount(
                            ToInvoiceCurrency(remainingStoreForLine), previewInvoice.PricesIncludeTax, currencyService, invoiceCurrency);
                        var lineTotal = currencyService.Round(matched.LineItem.Amount * matched.LineItem.Quantity, invoiceCurrency);
                        itemDiscountInvoice = Math.Min(itemDiscountInvoice, Math.Min(remainingInvoiceCap, lineTotal));
                    }

                    if (itemDiscountInvoice <= 0m)
                    {
                        continue;
                    }

                    var sku = lineIndex == 0
                        ? existingDiscountSku
                        : $"{existingDiscountSku}-{lineIndex}";
                    lineIndex++;

                    var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                        name: displayName,
                        sku: sku,
                        amount: -itemDiscountInvoice,
                        dependantLineItemSku: dependantSku,
                        orderId: attachOrder.Id,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
                            [Constants.ExtendedDataKeys.DiscountCode] = discount.Code ?? string.Empty,
                            [Constants.ExtendedDataKeys.DiscountName] = discount.Name,
                            [Constants.ExtendedDataKeys.DiscountCategory] = discount.Category.ToString(),
                            [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                            [Constants.ExtendedDataKeys.DiscountValue] = itemDiscountInvoice.ToString(CultureInfo.InvariantCulture),
                            ["PromotionalDiscountValueType"] = discount.ValueType.ToString(),
                            ["PromotionalDiscountValue"] = discount.Value.ToString(CultureInfo.InvariantCulture),
                            [Constants.ExtendedDataKeys.VisibleToCustomer] = true,
                            [Constants.ExtendedDataKeys.ApplyAfterTax] = discount.ApplyAfterTax
                        });
                    if (parentLineItemId.HasValue)
                    {
                        discountLineItem.SetParentLineItemId(parentLineItemId.Value);
                    }
                    discountLineItem.Order = attachOrder;

                    attachOrder.LineItems ??= [];
                    attachOrder.LineItems.Add(discountLineItem);
                    plannedDiscountLineItems.Add((attachOrder.Id, discountLineItem));
                    totalInvoiceDiscount += itemDiscountInvoice;
                }
            }

            if (plannedDiscountLineItems.Count == 0)
            {
                var cappedStoreOrderDiscount = discount.Category == DiscountCategory.FreeShipping
                    ? Math.Min(calculationResult.ShippingDiscountAmount, remainingShippingStore)
                    : Math.Min(calculationResult.TotalDiscountAmount, remainingSubTotalStore);
                var orderDiscountInvoice = ToInvoiceCurrency(cappedStoreOrderDiscount);
                var subTotal = previewOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                    .Sum(li => currencyService.Round(li.Amount * li.Quantity, invoiceCurrency));
                var maxAllowed = discount.Category == DiscountCategory.FreeShipping
                    ? Math.Min(orderDiscountInvoice, previewOrders.Sum(o => o.ShippingCost))
                    : Math.Min(orderDiscountInvoice, subTotal);

                if (maxAllowed <= 0m)
                {
                    result.AddErrorMessage("Calculated discount amount is zero or negative");
                    return;
                }

                var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                    name: displayName,
                    sku: existingDiscountSku,
                    amount: -maxAllowed,
                    orderId: targetPreviewOrder.Id,
                    extendedData: new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = discount.Code ?? string.Empty,
                        [Constants.ExtendedDataKeys.DiscountName] = discount.Name,
                        [Constants.ExtendedDataKeys.DiscountCategory] = discount.Category.ToString(),
                        [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                        [Constants.ExtendedDataKeys.DiscountValue] = maxAllowed.ToString(CultureInfo.InvariantCulture),
                        ["PromotionalDiscountValueType"] = discount.ValueType.ToString(),
                        ["PromotionalDiscountValue"] = discount.Value.ToString(CultureInfo.InvariantCulture),
                        [Constants.ExtendedDataKeys.VisibleToCustomer] = true,
                        [Constants.ExtendedDataKeys.ApplyAfterTax] = discount.ApplyAfterTax
                    });
                discountLineItem.Order = targetPreviewOrder;

                targetPreviewOrder.LineItems ??= [];
                targetPreviewOrder.LineItems.Add(discountLineItem);
                plannedDiscountLineItems.Add((targetPreviewOrder.Id, discountLineItem));
                totalInvoiceDiscount = maxAllowed;
            }

            // Recalculate invoice totals & external taxes OUTSIDE any EFCoreScope and OUTSIDE DiscountUsageLocks
            var recalcError = await RecalculateInvoiceTotalsAsync(
                previewInvoice,
                previewOrders,
                cancellationToken,
                db: null,
                skipExternalTaxProvider: false,
                preloadedOriginAddress: preloadedOriginAddress);
            if (!string.IsNullOrWhiteSpace(recalcError))
            {
                result.AddErrorMessage(recalcError);
                return;
            }
            ApplyPricingRateToStoreAmounts(previewInvoice, previewOrders);

            var previewOrderById = previewOrders.ToDictionary(o => o.Id);
            var previewLineById = previewOrders
                .SelectMany(o => o.LineItems ?? [])
                .ToDictionary(li => li.Id);

            // Phase 3: Hold the per-discount lock only across the short write EFCoreScope commit.
            using var discountLock = await DiscountUsageLocks.AcquireLockAsync(discount.Id, cancellationToken);
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var invoice = await db.Invoices
                    .AsSplitQuery()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId && !i.IsDeleted, cancellationToken);

                if (invoice == null)
                {
                    result.AddErrorMessage("Invoice not found");
                    return false;
                }

                if (invoice.IsCancelled)
                {
                    result.AddErrorMessage("Cannot apply a discount to a cancelled invoice");
                    return false;
                }

                var orders = invoice.Orders?.ToList() ?? [];
                var (canEdit, cannotEditReason) = CanEditInvoice(orders);
                if (!canEdit)
                {
                    result.AddErrorMessage(cannotEditReason ?? "Invoice cannot be edited");
                    return false;
                }

                var currentSignature = BuildInvoiceLineStateSignature(invoice, orders);
                if (!string.Equals(currentSignature, originalStateSignature, StringComparison.Ordinal))
                {
                    result.AddErrorMessage("Invoice was modified concurrently. Please try again.");
                    return false;
                }

                var currentDiscountLines = orders
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li => li.LineItemType == LineItemType.Discount)
                    .ToList();

                if (currentDiscountLines.Any(li =>
                    TryGetDiscountId(li) == discount.Id ||
                    string.Equals(li.Sku, existingDiscountSku, StringComparison.OrdinalIgnoreCase)))
                {
                    result.AddErrorMessage($"Discount '{discount.Name}' has already been applied to this invoice");
                    return false;
                }

                // Enforce per-customer usage limits directly on the active DbContext (both customer ID and billing email)
                if (discount.PerCustomerUsageLimit.HasValue)
                {
                    var customerUsageCount = await db.DiscountUsages
                        .AsNoTracking()
                        .CountAsync(u => u.DiscountId == discount.Id &&
                                         u.CustomerId == invoice.CustomerId &&
                                         !db.Invoices.Any(i => i.Id == u.InvoiceId && (i.IsDeleted || i.IsCancelled)),
                            cancellationToken);
                    if (customerUsageCount >= discount.PerCustomerUsageLimit.Value)
                    {
                        result.AddErrorMessage($"Customer has already reached the usage limit for discount '{discount.Name}'");
                        return false;
                    }

                    var billingEmail = invoice.BillingAddress?.Email?.Trim();
                    if (!string.IsNullOrWhiteSpace(billingEmail))
                    {
                        var normalizedEmail = billingEmail.ToLowerInvariant();
                        var emailUsageCount = await (
                            from u in db.DiscountUsages.AsNoTracking()
                            join inv in db.Invoices.AsNoTracking() on u.InvoiceId equals inv.Id
                            where u.DiscountId == discount.Id
                                  && !inv.IsDeleted
                                  && !inv.IsCancelled
                                  && inv.BillingAddress.Email != null
                                  && inv.BillingAddress.Email.ToLower() == normalizedEmail
                            select u.Id
                        ).CountAsync(cancellationToken);

                        if (emailUsageCount >= discount.PerCustomerUsageLimit.Value)
                        {
                            result.AddErrorMessage($"Customer has already reached the usage limit for discount '{discount.Name}'");
                            return false;
                        }
                    }
                }

                var ordersById = orders.ToDictionary(o => o.Id);
                foreach (var (orderId, plannedLine) in plannedDiscountLineItems)
                {
                    if (!ordersById.TryGetValue(orderId, out var trackedOrder))
                    {
                        result.AddErrorMessage("Target order no longer exists on invoice");
                        return false;
                    }

                    plannedLine.Order = trackedOrder;
                    trackedOrder.LineItems ??= [];
                    trackedOrder.LineItems.Add(plannedLine);
                    db.LineItems.Add(plannedLine);
                }

                // Copy authoritative precomputed totals, tax metadata, and line tax rates onto tracked entities
                invoice.SubTotal = previewInvoice.SubTotal;
                invoice.Discount = previewInvoice.Discount;
                invoice.AdjustedSubTotal = previewInvoice.AdjustedSubTotal;
                invoice.PaymentFee = previewInvoice.PaymentFee;
                invoice.Tax = previewInvoice.Tax;
                var totalBefore = invoice.Total;
                invoice.Total = previewInvoice.Total;
                invoice.SubTotalInStoreCurrency = previewInvoice.SubTotalInStoreCurrency;
                invoice.DiscountInStoreCurrency = previewInvoice.DiscountInStoreCurrency;
                invoice.TaxInStoreCurrency = previewInvoice.TaxInStoreCurrency;
                invoice.PaymentFeeInStoreCurrency = previewInvoice.PaymentFeeInStoreCurrency;
                invoice.TotalInStoreCurrency = previewInvoice.TotalInStoreCurrency;
                // A payment can have started since the preview was made
                invoice.ExtendedData = ExtendedDataMerger.Merge(invoice.ExtendedData, extendedDataBefore, previewInvoice.ExtendedData);

                foreach (var trackedOrder in orders)
                {
                    if (previewOrderById.TryGetValue(trackedOrder.Id, out var previewOrder))
                    {
                        trackedOrder.ShippingCost = previewOrder.ShippingCost;
                        trackedOrder.ShippingCostInStoreCurrency = previewOrder.ShippingCostInStoreCurrency;
                        trackedOrder.ExtendedData = ExtendedDataMerger.Merge(
                            trackedOrder.ExtendedData,
                            orderExtendedDataBefore.GetValueOrDefault(trackedOrder.Id, []),
                            previewOrder.ExtendedData);
                    }

                    foreach (var trackedLine in trackedOrder.LineItems ?? [])
                    {
                        if (previewLineById.TryGetValue(trackedLine.Id, out var previewLine))
                        {
                            trackedLine.IsTaxable = previewLine.IsTaxable;
                            trackedLine.TaxRate = previewLine.TaxRate;
                            trackedLine.AmountInStoreCurrency = previewLine.AmountInStoreCurrency;
                            trackedLine.CostInStoreCurrency = previewLine.CostInStoreCurrency;
                        }
                    }
                }

                // Atomically enforce usage limits & stage usage in merchelloDiscountUsages within this DbContext transaction
                var storeUsageAmount = ToStoreCurrency(totalInvoiceDiscount);
                var usageRecorded = await DiscountService.TryStageUsageInDbContextAsync(
                    db,
                    discount.Id,
                    invoice.Id,
                    invoice.CustomerId,
                    invoice.BillingAddress?.Email,
                    storeUsageAmount,
                    discount.TotalUsageLimit,
                    discount.PerCustomerUsageLimit,
                    excludedInvoiceIds: null,
                    logger,
                    cancellationToken,
                    firstOrderOnly: discount.FirstOrderOnly,
                    storeId: invoice.StoreId,
                    basketId: invoice.BasketId,
                    isDefaultStore: storeContext?.IsDefaultStore ?? true,
                    shippingEmail: invoice.ShippingAddress?.Email);

                if (!usageRecorded)
                {
                    result.AddErrorMessage($"Discount '{discount.Name}' has reached its usage limit or has already been recorded for this invoice");
                    return false;
                }

                // Add note to timeline
                var decimalPlaces = currencyService.GetDecimalPlaces(invoiceCurrency);
                var noteText = $"**Promotional Discount Applied**\n\n" +
                              $"Discount: {discount.Name}\n" +
                              (!string.IsNullOrWhiteSpace(discount.Code) ? $"Code: {discount.Code}\n" : "") +
                              $"Amount: -{currencyService.FormatWithSymbol(totalInvoiceDiscount, invoice.CurrencySymbol, decimalPlaces)}";

                invoice.Notes.Add(new InvoiceNote
                {
                    DateCreated = DateTime.UtcNow,
                    AuthorId = parameters.AuthorId,
                    Author = parameters.AuthorName ?? "System",
                    Description = noteText,
                    VisibleToCustomer = false
                });

                invoice.DateUpdated = DateTime.UtcNow;

                canBePaidByEdit = await PaidByEdit.CheckAsync(db, invoice, totalBefore, _paymentService, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation(
                    "Applied promotional discount '{DiscountName}' ({DiscountId}) to invoice {InvoiceId} for {Amount} {Currency}",
                    discount.Name, discount.Id, invoice.Id, totalInvoiceDiscount, invoiceCurrency);

                result.ResultObject = invoice;
                return true;
            });

            if (saved)
            {
                scope.Complete();
            }
        }, cancellationToken);

        // Publish InvoiceAggregateChangedNotification post-commit outside DB scope and lock (S07-02)
        if (result.Success && result.ResultObject != null)
        {
            try
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        result.ResultObject,
                        AggregateChangeType.Updated,
                        AggregateChangeSource.Invoice,
                        result.ResultObject),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error publishing InvoiceAggregateChangedNotification after applying promotional discount {DiscountId} to invoice {InvoiceId}.",
                    parameters.DiscountId,
                    parameters.InvoiceId);
            }

            if (canBePaidByEdit)
            {
                await PaidByEdit.PublishIfPaidAsync(efCoreScopeProvider, _paymentService, notificationPublisher, parameters.InvoiceId, logger);
            }
        }

        return result;
    }

    private async Task<(bool Found, Guid? InvoiceStoreId, (Guid StoreId, string? StoreKey, bool IsDefault)? ScopeTarget)> ResolveInvoiceStoreScopeTargetAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var resolved = await scope.ExecuteWithContextAsync(async db =>
        {
            var row = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => i.Id == invoiceId && !i.IsDeleted)
                .Select(i => new { i.Id, i.StoreId })
                .FirstOrDefaultAsync(cancellationToken);

            if (row == null)
            {
                return (false, (Guid?)null, ((Guid StoreId, string? StoreKey, bool IsDefault)?)null);
            }

            (Guid StoreId, string? StoreKey, bool IsDefault)? target = null;
            if (storeContext != null)
            {
                if (row.StoreId.HasValue && row.StoreId.Value != Guid.Empty)
                {
                    if (storeContext.IsAllStoresScope || storeContext.CurrentStoreId != row.StoreId.Value)
                    {
                        var st = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.Id == row.StoreId.Value)
                            .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                            .FirstOrDefaultAsync(cancellationToken);

                        target = st != null
                            ? (st.Id, st.StoreKey, st.IsDefault)
                            : (row.StoreId.Value, (string?)null, false);
                    }
                }
                else if (storeContext.IsAllStoresScope)
                {
                    var defaultSt = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                        .FirstOrDefaultAsync(cancellationToken);

                    target = defaultSt != null
                        ? (defaultSt.Id, defaultSt.StoreKey, defaultSt.IsDefault)
                        : (Guid.Empty, Constants.MultiStore.DefaultStoreKey, true);
                }
            }

            return (true, row.StoreId, target);
        });
        scope.Complete();
        return resolved;
    }

    private static string BuildInvoiceLineStateSignature(Invoice invoice, IReadOnlyCollection<Order> orders)
    {
        var orderParts = orders
            .OrderBy(o => o.Id)
            .Select(o =>
            {
                var lineParts = (o.LineItems ?? [])
                    .OrderBy(li => li.Id)
                    .Select(li => FormattableString.Invariant($"{li.Id:N}:{li.LineItemType}:{li.Quantity}:{li.Amount:F4}:{li.TaxRate:F4}"));
                return FormattableString.Invariant($"{o.Id:N}:{o.Status}:{o.ShippingCost:F4}:[{string.Join(",", lineParts)}]");
            });

        return FormattableString.Invariant($"{invoice.Total:F4}|{invoice.Tax:F4}|{string.Join("|", orderParts)}");
    }

    private static async Task<DiscountContext> BuildDiscountContextForInvoiceAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<Order> orders,
        string storeCurrency,
        List<Guid> appliedDiscountIds,
        Func<decimal, decimal?, decimal> toStoreCurrency,
        DiscountSelectionMode selectionMode,
        CancellationToken cancellationToken)
    {
        var eligibleEntries = orders
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, LineItem: li)))
            .Where(x => x.LineItem.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var productIds = eligibleEntries
            .Where(x => x.LineItem.ProductId.HasValue)
            .Select(x => x.LineItem.ProductId!.Value)
            .Distinct()
            .ToList();

        var productLookup = productIds.Count > 0
            ? await db.Products
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.ProductRoot!)
                    .ThenInclude(pr => pr.Collections)
                .Include(p => p.Filters)
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken)
            : new Dictionary<Guid, Product>();

        var warehouseIds = orders.Select(o => o.WarehouseId).Where(id => id != Guid.Empty).Distinct().ToList();
        var warehouseSupplierLookup = warehouseIds.Count > 0
            ? await db.Warehouses
                .AsNoTracking()
                .Where(w => warehouseIds.Contains(w.Id))
                .ToDictionaryAsync(w => w.Id, w => w.SupplierId, cancellationToken)
            : new Dictionary<Guid, Guid?>();

        var productEntries = eligibleEntries
            .Where(x => x.LineItem.LineItemType == LineItemType.Product)
            .ToList();
        var productsById = productEntries.ToDictionary(x => x.LineItem.Id, x => x.LineItem);
        var productsByOrderAndSku = productEntries
            .Where(x => !string.IsNullOrWhiteSpace(x.LineItem.Sku))
            .GroupBy(x => (x.Order.Id, Sku: x.LineItem.Sku!))
            .ToDictionary(g => g.Key, g => g.First().LineItem);

        var contextLineItems = new List<DiscountContextLineItem>();
        var storeSubTotal = 0m;

        foreach (var (order, lineItem) in eligibleEntries)
        {
            var unitPriceStore = lineItem.ToContainerAmount(
                toStoreCurrency(lineItem.Amount, lineItem.AmountInStoreCurrency),
                invoice.PricesIncludeTax);
            var lineTotalStore = unitPriceStore * lineItem.Quantity;
            storeSubTotal += lineTotalStore;

            var isAddon = lineItem.LineItemType == LineItemType.Addon;
            LineItem? parentLineItem = null;
            if (isAddon)
            {
                var parentId = lineItem.GetParentLineItemId();
                if (parentId.HasValue)
                {
                    productsById.TryGetValue(parentId.Value, out parentLineItem);
                }

                if (parentLineItem == null && !string.IsNullOrWhiteSpace(lineItem.DependantLineItemSku))
                {
                    productsByOrderAndSku.TryGetValue((order.Id, lineItem.DependantLineItemSku), out parentLineItem);
                }
            }

            var effectiveProductId = lineItem.ProductId ?? parentLineItem?.ProductId;
            var ctxItem = new DiscountContextLineItem
            {
                LineItemId = lineItem.Id,
                ProductId = effectiveProductId ?? Guid.Empty,
                Sku = lineItem.Sku ?? string.Empty,
                Quantity = lineItem.Quantity,
                UnitPrice = unitPriceStore,
                LineTotal = lineTotalStore,
                IsTaxable = lineItem.IsTaxable,
                TaxRate = lineItem.TaxRate,
                IsAddon = isAddon,
                ParentLineItemId = parentLineItem?.Id,
                WarehouseId = order.WarehouseId,
                SupplierId = warehouseSupplierLookup.GetValueOrDefault(order.WarehouseId)
            };

            if (effectiveProductId.HasValue && productLookup.TryGetValue(effectiveProductId.Value, out var product))
            {
                ctxItem.ProductRootId = product.ProductRootId;
                ctxItem.ProductTypeId = product.ProductRoot?.ProductTypeId;
                ctxItem.CollectionIds = product.ProductRoot?.Collections.Select(c => c.Id).ToList() ?? [];
                ctxItem.ProductFilterIds = product.Filters.Select(f => f.Id).ToList();
            }

            contextLineItems.Add(ctxItem);
        }

        var activeOrders = orders
            .Where(o => o.Status != OrderStatus.Cancelled)
            .ToList();
        var storeShippingTotal = activeOrders.Sum(o => toStoreCurrency(o.ShippingCost, o.ShippingCostInStoreCurrency));
        var selectedShippingOptionIds = activeOrders
            .Where(o => o.ShippingOptionId != Guid.Empty || !string.IsNullOrWhiteSpace(o.ShippingProviderKey))
            .Select(o => o.ShippingOptionId != Guid.Empty ? o.ShippingOptionId : Guid.Empty)
            .Distinct()
            .ToList();
        var contextShippingOptions = activeOrders
            .Select(o =>
            {
                Guid? optionId = o.ShippingOptionId != Guid.Empty ? o.ShippingOptionId : null;
                string? selectionKey = optionId.HasValue
                    ? Shipping.Extensions.SelectionKeyExtensions.ForShippingOption(optionId.Value)
                    : (!string.IsNullOrWhiteSpace(o.ShippingProviderKey) && !string.IsNullOrWhiteSpace(o.ShippingServiceCode)
                        ? Shipping.Extensions.SelectionKeyExtensions.ForDynamicProvider(o.ShippingProviderKey, o.ShippingServiceCode)
                        : null);
                return new DiscountContextShippingOption
                {
                    GroupId = o.Id,
                    ShippingOptionId = optionId,
                    SelectionKey = selectionKey,
                    Cost = Math.Max(0m, toStoreCurrency(o.ShippingCost, o.ShippingCostInStoreCurrency))
                };
            })
            .ToList();

        return new DiscountContext
        {
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            BasketId = invoice.BasketId,
            ExcludeInvoiceId = invoice.Id,
            SubTotal = storeSubTotal,
            ShippingTotal = storeShippingTotal,
            CurrencyCode = storeCurrency,
            PresentmentCurrencyCode = invoice.CurrencyCode,
            PresentmentToStoreRate = invoice.PricingExchangeRate ?? 1m,
            PricesIncludeTax = invoice.PricesIncludeTax,
            IsTaxExempt = IsInvoiceTaxExempt(invoice),
            ShippingAddress = invoice.ShippingAddress,
            BillingAddress = invoice.BillingAddress,
            Channel = invoice.Source?.Type ?? Constants.InvoiceSources.Web,
            MarketId = invoice.MarketId,
            SelectionMode = selectionMode,
            SelectedShippingOptionId = selectedShippingOptionIds.Count > 0 ? selectedShippingOptionIds[0] : null,
            SelectedShippingOptionIds = selectedShippingOptionIds,
            ShippingOptions = contextShippingOptions,
            AppliedDiscountIds = appliedDiscountIds,
            LineItems = contextLineItems
        };
    }

    private (
        DiscountContext WorkingContext,
        Dictionary<Guid, decimal> RemainingLineById,
        decimal RemainingSubTotal,
        decimal RemainingShipping) CreateRemainingDiscountContextForInvoice(
        DiscountContext source,
        List<Order> orders,
        List<LineItem> existingDiscounts,
        DiscountCategory category,
        string storeCurrency,
        Func<decimal, decimal?, decimal> toStoreCurrency)
    {
        var remainingLineById = source.LineItems.ToDictionary(li => li.LineItemId, li => Math.Max(0m, li.LineTotal));
        var remainingSubTotal = Math.Max(0m, source.SubTotal);
        var remainingShipping = Math.Max(0m, source.ShippingTotal);

        var productItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        foreach (var existing in existingDiscounts)
        {
            var discountAbsStore = Math.Abs(toStoreCurrency(existing.Amount, existing.AmountInStoreCurrency));
            if (existing.IsShippingDiscount())
            {
                remainingShipping = Math.Max(0m, remainingShipping - discountAbsStore);
                continue;
            }

            var parentId = existing.GetParentLineItemId();
            var isLinked = parentId.HasValue || !string.IsNullOrEmpty(existing.DependantLineItemSku);
            if (isLinked)
            {
                var target = parentId.HasValue
                    ? productItems.FirstOrDefault(p => p.Id == parentId.Value)
                    : productItems.FirstOrDefault(p =>
                        (!existing.OrderId.HasValue || p.OrderId == existing.OrderId) &&
                        string.Equals(p.Sku, existing.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));

                if (target != null && remainingLineById.TryGetValue(target.Id, out var currentRemaining))
                {
                    var capped = Math.Min(target.ToContainerAmount(discountAbsStore, source.PricesIncludeTax), currentRemaining);
                    remainingLineById[target.Id] = Math.Max(0m, currentRemaining - capped);
                    remainingSubTotal = Math.Max(0m, remainingSubTotal - capped);
                }
            }
            else
            {
                remainingSubTotal = Math.Max(0m, remainingSubTotal - Math.Min(discountAbsStore, remainingSubTotal));
            }
        }

        var remainingLineSum = remainingLineById.Values.Sum();
        var orderScale = category == DiscountCategory.AmountOffOrder &&
                         remainingLineSum > 0m &&
                         remainingSubTotal < remainingLineSum
            ? remainingSubTotal / remainingLineSum
            : 1m;

        var workingItems = source.LineItems.Select(li =>
        {
            var baseRemaining = remainingLineById.GetValueOrDefault(li.LineItemId, Math.Max(0m, li.LineTotal));
            var effectiveLineTotal = orderScale < 1m
                ? currencyService.Round(baseRemaining * orderScale, storeCurrency)
                : baseRemaining;
            var effectiveUnitPrice = li.Quantity > 0
                ? effectiveLineTotal / li.Quantity
                : 0m;

            return new DiscountContextLineItem
            {
                LineItemId = li.LineItemId,
                ProductId = li.ProductId,
                ProductRootId = li.ProductRootId,
                CollectionIds = li.CollectionIds,
                ProductFilterIds = li.ProductFilterIds,
                ProductTypeId = li.ProductTypeId,
                SupplierId = li.SupplierId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Quantity = li.Quantity,
                UnitPrice = effectiveUnitPrice,
                LineTotal = effectiveLineTotal,
                IsTaxable = li.IsTaxable,
                TaxRate = li.TaxRate,
                IsAddon = li.IsAddon,
                ParentLineItemId = li.ParentLineItemId
            };
        }).ToList();

        var workingShippingOptions = ScaleRemainingShippingOptions(
            source.ShippingOptions,
            source.ShippingTotal,
            remainingShipping,
            storeCurrency);

        var workingContext = new DiscountContext
        {
            CustomerId = source.CustomerId,
            CustomerEmail = source.CustomerEmail,
            BasketId = source.BasketId,
            ExcludeInvoiceId = source.ExcludeInvoiceId,
            SubTotal = remainingSubTotal,
            ShippingTotal = remainingShipping,
            CurrencyCode = source.CurrencyCode,
            PresentmentCurrencyCode = source.PresentmentCurrencyCode,
            PresentmentToStoreRate = source.PresentmentToStoreRate,
            PricesIncludeTax = source.PricesIncludeTax,
            IsTaxExempt = source.IsTaxExempt,
            ShippingAddress = source.ShippingAddress,
            BillingAddress = source.BillingAddress,
            Channel = source.Channel,
            MarketId = source.MarketId,
            SelectionMode = source.SelectionMode,
            SelectedShippingOptionId = source.SelectedShippingOptionId,
            SelectedShippingOptionIds = source.SelectedShippingOptionIds,
            ShippingOptions = workingShippingOptions,
            CustomerSegmentIds = source.CustomerSegmentIds,
            AppliedDiscountIds = source.AppliedDiscountIds,
            LineItems = workingItems
        };

        return (workingContext, remainingLineById, remainingSubTotal, remainingShipping);
    }

    private List<DiscountContextShippingOption> ScaleRemainingShippingOptions(
        List<DiscountContextShippingOption> sourceOptions,
        decimal sourceShippingTotal,
        decimal remainingShipping,
        string currencyCode)
    {
        if (sourceOptions.Count == 0)
        {
            return [];
        }

        if (remainingShipping <= 0m)
        {
            return sourceOptions
                .Select(o => new DiscountContextShippingOption
                {
                    GroupId = o.GroupId,
                    ShippingOptionId = o.ShippingOptionId,
                    SelectionKey = o.SelectionKey,
                    Cost = 0m
                })
                .ToList();
        }

        var sourceSum = sourceOptions.Sum(o => Math.Max(0m, o.Cost));
        if (sourceSum <= 0m || remainingShipping >= sourceSum)
        {
            return sourceOptions
                .Select(o => new DiscountContextShippingOption
                {
                    GroupId = o.GroupId,
                    ShippingOptionId = o.ShippingOptionId,
                    SelectionKey = o.SelectionKey,
                    Cost = Math.Max(0m, o.Cost)
                })
                .ToList();
        }

        var totalToDeduct = Math.Min(sourceSum, Math.Max(0m, sourceSum - remainingShipping));
        var remainingDeduction = totalToDeduct;
        var scaled = new List<DiscountContextShippingOption>(sourceOptions.Count);
        var positiveIndices = sourceOptions
            .Select((opt, idx) => (opt, idx))
            .Where(x => x.opt.Cost > 0m)
            .Select(x => x.idx)
            .ToList();
        var lastPositiveIdx = positiveIndices.Count > 0 ? positiveIndices[^1] : -1;

        for (var i = 0; i < sourceOptions.Count; i++)
        {
            var opt = sourceOptions[i];
            var baseCost = Math.Max(0m, opt.Cost);
            decimal newCost;
            if (baseCost <= 0m || remainingDeduction <= 0m)
            {
                newCost = baseCost;
            }
            else if (i == lastPositiveIdx)
            {
                var deduction = Math.Min(baseCost, remainingDeduction);
                newCost = Math.Max(0m, currencyService.Round(baseCost - deduction, currencyCode));
                remainingDeduction = Math.Max(0m, currencyService.Round(remainingDeduction - deduction, currencyCode));
            }
            else
            {
                var deduction = Math.Min(baseCost, currencyService.Round(totalToDeduct * (baseCost / sourceSum), currencyCode));
                newCost = Math.Max(0m, currencyService.Round(baseCost - deduction, currencyCode));
                remainingDeduction = Math.Max(0m, currencyService.Round(remainingDeduction - deduction, currencyCode));
            }

            scaled.Add(new DiscountContextShippingOption
            {
                GroupId = opt.GroupId,
                ShippingOptionId = opt.ShippingOptionId,
                SelectionKey = opt.SelectionKey,
                Cost = newCost
            });
        }

        return scaled;
    }

    private static bool IsInvoiceTaxExempt(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var taxExemptObj))
        {
            return false;
        }

        var unwrapped = taxExemptObj.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }

    private static string? GetInvoiceTaxExemptionNumber(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxExemptionNumber, out var raw))
        {
            return null;
        }

        var value = raw.UnwrapJsonElement()?.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }


    /// <inheritdoc />
    public async Task<Invoice?> GetUnpaidInvoiceForBasketAsync(Guid basketId, CancellationToken cancellationToken = default)
    {
        (Invoice? Invoice, Basket? Basket) result;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            result = await scope.ExecuteWithContextAsync(async db =>
            {
                // Get the basket (LineItems is stored as JSON, automatically deserialized)
                var basket = await db.Baskets
                    .AsNoTracking()
                    .FirstOrDefaultAsync(b => b.Id == basketId, cancellationToken);

                if (basket == null)
                {
                    return (Invoice: (Invoice?)null, Basket: (Basket?)null);
                }

                // Query directly on BasketId column - efficient indexed lookup
                // Include orders and line items for content validation
                var invoice = await db.Invoices
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(i => i.Payments)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .Where(i => i.BasketId == basketId && !i.IsDeleted && !i.IsCancelled)
                    .OrderByDescending(i => i.DateCreated)
                    .FirstOrDefaultAsync(cancellationToken);

                return (Invoice: invoice, Basket: basket);
            });
            scope.Complete();
        }

        var invoice = result.Invoice;
        var basket = result.Basket;

        if (invoice == null || basket == null)
        {
            return null;
        }

        // Check if invoice has already been paid or confirmed (e.g. Purchase Order or published confirmation)
        if (HasSuccessfulPayment(invoice.Payments) ||
            !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
            invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished))
        {
            logger.LogInformation(
                "Invoice {InvoiceId} for basket {BasketId} is already paid or confirmed.",
                invoice.Id, basketId);
            return null;
        }

        // Validate that basket hasn't been modified since invoice was created
        // If basket was updated after invoice creation, the invoice may have stale data
        if (basket.DateUpdated > invoice.DateCreated)
        {
            logger.LogInformation(
                "Basket {BasketId} was modified ({BasketUpdated}) after invoice {InvoiceId} was created ({InvoiceCreated}). Will create new invoice instead.",
                basketId, basket.DateUpdated, invoice.Id, invoice.DateCreated);
            return null;
        }

        // The shopper signed in after the invoice was made. A new one belongs to the account from the start.
        if (OrderPlacedWithoutAccount.IsMarked(invoice) &&
            basket.CustomerId == invoice.CustomerId &&
            !invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DraftOrderId))
        {
            logger.LogInformation(
                "Invoice {InvoiceId} for basket {BasketId} was made before the shopper signed in. Will create new invoice instead.",
                invoice.Id, basketId);
            return null;
        }

        // Validate basket contents match invoice - ensures we don't reuse stale invoice data
        // The exemption is not stored on the basket: work it out again as checkout does.
        var (isTaxExempt, _) = await CustomerTaxExemption.ResolveAsync(basket, customerService, _storeSettingsService, cancellationToken);
        if (!BasketMatchesInvoice(basket, invoice, isTaxExempt))
        {
            logger.LogInformation(
                "Basket {BasketId} contents do not match invoice {InvoiceId}. Will create new invoice instead.",
                basketId, invoice.Id);
            return null;
        }

        // An invoice that the agent made is not for the buyer: paying a new one claims the session for them first.
        if (IsAgentOrder(invoice.Source) &&
            !ProtocolExecutionContext.IsProtocolExecution &&
            protocolSessionStore != null &&
            await protocolSessionStore.GetByIdAsync(basketId, cancellationToken) is { } agentSession &&
            agentSession.Status != ProtocolSessionStatuses.BuyerIsPaying)
        {
            return null;
        }

        logger.LogInformation(
            "Found existing unpaid invoice {InvoiceId} for basket {BasketId}",
            invoice.Id, basketId);

        return invoice;
    }

    /// <inheritdoc />
    public async Task<Invoice?> GetPaidInvoiceForBasketAsync(Guid basketId, CancellationToken cancellationToken = default)
    {
        if (basketId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var candidates = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .AsNoTracking()
                .Include(i => i.Payments)
                .Where(i => i.BasketId == basketId && !i.IsDeleted && !i.IsCancelled)
                .OrderByDescending(i => i.DateCreated)
                .Take(5)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return candidates.FirstOrDefault(inv =>
            HasSuccessfulPayment(inv.Payments) ||
            !string.IsNullOrWhiteSpace(inv.PurchaseOrder) ||
            inv.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished));
    }

    /// <inheritdoc />
    public async Task<bool> HasReleasableUnpaidInvoiceReservationsAsync(Guid basketId, CancellationToken cancellationToken = default)
    {
        if (basketId == Guid.Empty)
        {
            return false;
        }

        var releasable = await GetReleasableUnpaidInvoiceReservationsAsync(basketId, cancellationToken);
        return releasable.Count > 0;
    }

    /// <inheritdoc />
    public Task PublishDeferredInvoiceNotificationsAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
        TryPublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryPublishDeferredInvoiceNotificationsAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        // As a whole after the release of the invoice lock, not only the notifications: the basket is deleted after them
        return HeldLock.TryHoldBack(PublishHeldBackAsync) || await PublishAsync();

        Task<bool> PublishAsync() => DeferredNotificationLocks.ExecuteAsync(
            invoiceId,
            () => PublishDeferredInvoiceNotificationsLockedAsync(invoiceId),
            CancellationToken.None,
            goOnWhenBusy: logger);

        async Task PublishHeldBackAsync()
        {
            try
            {
                await PublishAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing deferred notifications for invoice {InvoiceId} after the release of a lock.", invoiceId);
            }
        }
    }

    private async Task<bool> PublishDeferredInvoiceNotificationsLockedAsync(Guid invoiceId)
    {
        // Post-payment deferred notifications must complete even if the caller's HTTP request
        // disconnects after payment commit.
        var postCommitCt = CancellationToken.None;

        // Atomically claim the publish flag across nodes via conditional SQL update (CAS on ExtendedData)
        // BEFORE publishing notifications so concurrent return-URL and webhook calls on any node
        // cannot double-send emails or webhooks.
        var isNothingToSend = false;
        UnfinishedWork? interrupted = null;

        // When this fails nothing is marked yet, so nobody would announce the order later
        var claimed = await TransientDatabaseRetry.ExecuteAsync(
            ClaimAsync, logger, $"Claiming the announcements of invoice {invoiceId}", postCommitCt);

        async Task<bool> ClaimAsync()
        {
            isNothingToSend = false;
            interrupted = null;
            using var claimScope = efCoreScopeProvider.CreateScope();
            var isClaimed = await claimScope.ExecuteWriteWithContextAsync(async db =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var inv = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == invoiceId, postCommitCt);
                    if (inv == null || inv.IsDeleted || inv.IsCancelled)
                    {
                        isNothingToSend = true;
                        return false;
                    }

                    var now = DateTime.UtcNow;
                    interrupted = UnfinishedWork.Get(inv.ExtendedData, UnfinishedWork.AnnouncementsKey);
                    if (inv.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished) &&
                        (interrupted is not { IsGivenUp: false } || !interrupted.IsInterrupted(now) ||
                         await UnfinishedWorkStore.IsLeftAloneAsync(db, inv, interrupted.StartedAtUtc, postCommitCt)))
                    {
                        isNothingToSend = true;
                        return false;
                    }

                    var previousExtendedData = new Dictionary<string, object>(inv.ExtendedData);
                    var updatedExtendedData = new Dictionary<string, object>(inv.ExtendedData)
                    {
                        [Constants.ExtendedDataKeys.NotificationsPublished] = true
                    };
                    (interrupted?.Repeat(now) ?? UnfinishedWork.Start(now)).Set(updatedExtendedData, UnfinishedWork.AnnouncementsKey);

                    var rowsAffected = await db.Invoices
                        .Where(i => i.Id == invoiceId &&
                                    !i.IsDeleted &&
                                    !i.IsCancelled &&
                                    i.ExtendedData == previousExtendedData)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(i => i.ExtendedData, updatedExtendedData)
                            .SetProperty(i => i.DateUpdated, DateTime.UtcNow),
                            postCommitCt);

                    if (rowsAffected == 1)
                    {
                        return true;
                    }
                }

                return false;
            });
            claimScope.Complete();
            return isClaimed;
        }

        if (!claimed)
        {
            logger.LogDebug("Deferred notifications already published or invoice unavailable for {InvoiceId}, skipping", invoiceId);
            return isNothingToSend;
        }

        try
        {
            using var repeated = interrupted == null
                ? null
                : (await RepeatedNotifications.LoadAsync(efCoreScopeProvider, invoiceId, interrupted.StartedAtUtc)).Begin();

            // Load full invoice with orders for notifications inside try so any failure rolls back the claim
            var invoice = await GetInvoiceAsync(invoiceId, postCommitCt);
            if (invoice == null)
            {
                logger.LogWarning("Cannot publish deferred notifications: invoice {InvoiceId} not found. Clearing publish claim for retry.", invoiceId);
                await RollbackDeferredNotificationsClaimAsync(invoiceId, postCommitCt);
                return false;
            }

            await notificationPublisher.PublishAsync(new InvoiceSavedNotification(invoice), postCommitCt);

            if (invoice.Orders != null)
            {
                foreach (var order in invoice.Orders)
                {
                    await notificationPublisher.PublishAsync(new OrderCreatedNotification(order), postCommitCt);
                }

                foreach (var order in invoice.Orders)
                {
                    await notificationPublisher.PublishAsync(new OrderSavedNotification(order), postCommitCt);
                }
            }

            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    invoice,
                    AggregateChangeType.Created,
                    AggregateChangeSource.Invoice,
                    invoice),
                postCommitCt);

            // Delete the settled basket row AFTER notifications (including AbandonedCheckoutConversionHandler)
            // complete so ON DELETE SET NULL never races abandoned-checkout attribution and authenticated
            // member carts never resurrect completed orders.
            if (invoice.BasketId.HasValue && invoice.BasketId.Value != Guid.Empty)
            {
                try
                {
                    using var deleteBasketScope = efCoreScopeProvider.CreateScope();
                    await deleteBasketScope.ExecuteWriteWithContextAsync(async db =>
                        await db.Baskets
                            .Where(b => b.Id == invoice.BasketId.Value)
                            .ExecuteDeleteAsync(postCommitCt));
                    deleteBasketScope.Complete();
                }
                catch (Exception basketEx)
                {
                    logger.LogWarning(
                        basketEx,
                        "Failed to delete settled basket {BasketId} after completing invoice {InvoiceId}.",
                        invoice.BasketId.Value,
                        invoiceId);
                }
            }

            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.AnnouncementsKey, logger);
            if (interrupted != null)
            {
                logger.LogWarning("Announcing the new order of invoice {InvoiceId} was interrupted before. The rest is announced now.", invoiceId);
            }

            logger.LogInformation(
                "Deferred notifications published for invoice {InvoiceId} after payment confirmation",
                invoiceId);
            return true;
        }
        catch (Exception ex)
        {
            // Roll back the claimed flag with CancellationToken.None so a subsequent retry (e.g., webhook) can deliver notifications.
            // The mark of unfinished work stays, so that UnfinishedOrderJob does it when nobody else tries again.
            logger.LogError(ex,
                "Error publishing deferred notifications for invoice {InvoiceId}. Clearing publish claim for retry.",
                invoiceId);
            await RollbackDeferredNotificationsClaimAsync(invoiceId, postCommitCt);
            return false;
        }
    }

    private async Task RollbackDeferredNotificationsClaimAsync(Guid invoiceId, CancellationToken ct)
    {
        try
        {
            using var rollbackScope = efCoreScopeProvider.CreateScope();
            await rollbackScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var inv = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
                    if (inv == null || !inv.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished))
                    {
                        return true;
                    }

                    var previousExtendedData = new Dictionary<string, object>(inv.ExtendedData);
                    var updatedExtendedData = new Dictionary<string, object>(inv.ExtendedData);
                    updatedExtendedData.Remove(Constants.ExtendedDataKeys.NotificationsPublished);

                    var rowsAffected = await db.Invoices
                        .Where(i => i.Id == invoiceId &&
                                    i.ExtendedData == previousExtendedData)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(i => i.ExtendedData, updatedExtendedData)
                            .SetProperty(i => i.DateUpdated, DateTime.UtcNow),
                            ct);

                    if (rowsAffected == 1)
                    {
                        return true;
                    }
                }

                return true;
            });
            rollbackScope.Complete();
        }
        catch (Exception rollbackEx)
        {
            logger.LogWarning(rollbackEx,
                "Failed to roll back NotificationsPublished claim for invoice {InvoiceId}.",
                invoiceId);
        }
    }

    private async Task<(List<Guid> SupersededIds, List<StockReleaseItem> PendingStockReleases, string? BlockedReason)> SupersedePreviousUnpaidInvoicesAsync(
        MerchelloDbContext db,
        Guid? basketId,
        Guid currentInvoiceId,
        string replacementInvoiceNumber,
        CancellationToken cancellationToken,
        Guid? extraInvoiceIdToSupersede = null,
        List<(Order Order, OrderStatus Before)>? cancelledOrders = null)
    {
        if (!basketId.HasValue && !extraInvoiceIdToSupersede.HasValue)
        {
            return ([], [], null);
        }

        const string alreadyCheckedOut = "This basket has already been checked out.";
        var supersededAt = DateTime.UtcNow;
        var reason = $"{LatePaymentHandler.SupersededReason} {replacementInvoiceNumber}";

        var invoiceIds = await LatePaymentHandler.LockInvoicesAsync(db, basketId, extraInvoiceIdToSupersede, cancellationToken);

        var staleInvoices = await LatePaymentHandler.LoadEachAsync(
            db.Invoices
                .Include(i => i.Payments)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.Shipments)
                .AsSplitQuery()
                .Where(i => i.Id != currentInvoiceId &&
                            !i.IsDeleted &&
                            !i.IsCancelled),
            invoiceIds,
            cancellationToken);

        if (staleInvoices.Count == 0)
        {
            // If this basket already had an earlier invoice AND its basket row has been deleted,
            // refuse to mint a duplicate invoice from a stale in-memory basket snapshot.
            if (basketId.HasValue && basketId.Value != Guid.Empty)
            {
                var basketStillExists = await db.Baskets
                    .AsNoTracking()
                    .AnyAsync(b => b.Id == basketId.Value, cancellationToken);
                if (!basketStillExists)
                {
                    var hadPriorInvoiceForBasket = await db.Invoices
                        .AsNoTracking()
                        .AnyAsync(
                            i => invoiceIds.Contains(i.Id) && i.BasketId == basketId.Value && i.Id != currentInvoiceId,
                            cancellationToken);
                    if (hadPriorInvoiceForBasket)
                    {
                        logger.LogWarning(
                            "Blocking duplicate invoice creation for basket {BasketId}: basket row was already deleted after prior checkout.",
                            basketId.Value);
                        return ([], [], alreadyCheckedOut);
                    }
                }
            }
        }

        // Abort invoice creation if any non-deleted, non-cancelled invoice for this basket or draft order is already paid,
        // confirmed via Purchase Order, or has published confirmation notifications — never mint a second order for a settled basket.
        foreach (var existing in staleInvoices)
        {
            if ((basketId.HasValue && existing.BasketId == basketId) || existing.Id == extraInvoiceIdToSupersede)
            {
                var isSettledOrConfirmed =
                    HasSuccessfulPayment(existing.Payments) ||
                    !string.IsNullOrWhiteSpace(existing.PurchaseOrder) ||
                    existing.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished);

                if (isSettledOrConfirmed)
                {
                    logger.LogWarning(
                        "Blocking duplicate invoice creation for basket {BasketId}: invoice {InvoiceId} is already paid or confirmed.",
                        basketId,
                        existing.Id);
                    return ([], [], alreadyCheckedOut);
                }
            }
        }

        // A payment in flight, or money held for a cancelled order, must be dealt with before this basket is charged again.
        var holdCandidates = basketId is { } holdBasketId && holdBasketId != Guid.Empty
            ? await LatePaymentHandler.LoadHoldCandidatesAsync(db, holdBasketId, invoiceIds, cancellationToken)
            : [];
        if (LatePaymentHandler.GetPaymentHold(
                holdCandidates.Where(i => i.Id != currentInvoiceId).Concat(staleInvoices),
                supersededAt) is { } paymentHold)
        {
            logger.LogInformation(
                "Keeping the earlier invoices for basket {BasketId}: a payment is in flight or held.",
                basketId);
            return ([], [], paymentHold.Message);
        }

        var supersededIds = new List<Guid>();
        var pendingReleases = new List<StockReleaseItem>();

        foreach (var staleInvoice in staleInvoices)
        {
            if (HasSuccessfulPayment(staleInvoice.Payments))
            {
                logger.LogInformation(
                    "Skipping supersede for invoice {InvoiceId}: successful payment already exists",
                    staleInvoice.Id);
                continue;
            }

            var activeOrders = (staleInvoice.Orders ?? [])
                .Where(o => o.Status != OrderStatus.Cancelled)
                .ToList();

            if (activeOrders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
            {
                logger.LogWarning(
                    "Skipping supersede for invoice {InvoiceId}: contains shipped/partially shipped/completed orders",
                    staleInvoice.Id);
                continue;
            }

            Order? nonCancellableOrder = null;
            foreach (var order in activeOrders)
            {
                var canTransition = await statusHandler.CanTransitionAsync(order, OrderStatus.Cancelled, cancellationToken);
                if (!canTransition)
                {
                    nonCancellableOrder = order;
                    break;
                }
            }

            if (nonCancellableOrder != null)
            {
                logger.LogWarning(
                    "Skipping supersede for invoice {InvoiceId}: order {OrderId} cannot transition to Cancelled",
                    staleInvoice.Id,
                    nonCancellableOrder.Id);
                continue;
            }

            foreach (var order in activeOrders)
            {
                pendingReleases.AddRange(await CollectOrderStockReleasesAsync(db, order, cancellationToken));

                var oldStatus = order.Status;
                await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                order.CancellationReason = reason;
                order.DateUpdated = supersededAt;
                await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Cancelled, cancellationToken);
                cancelledOrders?.Add((order, oldStatus));
            }

            staleInvoice.IsCancelled = true;
            staleInvoice.DateCancelled = supersededAt;
            staleInvoice.CancellationReason = reason;
            staleInvoice.CancelledBy = "System";
            staleInvoice.DateUpdated = supersededAt;
            staleInvoice.Notes.Add(new InvoiceNote
            {
                DateCreated = supersededAt,
                Author = "System",
                VisibleToCustomer = false,
                Description = $"Invoice superseded by newer checkout attempt ({replacementInvoiceNumber})."
            });

            supersededIds.Add(staleInvoice.Id);
        }

        if (supersededIds.Count > 0)
        {
            await ReleaseBulkCouponCodesForInvoicesAsync(db, supersededIds, cancellationToken);
        }

        return (supersededIds, pendingReleases, null);
    }

    private static async Task<List<Guid>> CancelPreparingShipmentsAndCollectReversalsAsync(
        MerchelloDbContext db,
        Order order,
        List<StockReversalItem> pendingStockReversals,
        CancellationToken cancellationToken)
    {
        var cancelledShipmentIds = new List<Guid>();
        var preparingShipments = (order.Shipments ?? [])
            .Where(s => s.Status is ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup)
            .ToList();
        if (preparingShipments.Count == 0)
        {
            return cancelledShipmentIds;
        }

        var goods = OrderGoods.HasStockRecords(order) ? await OrderGoods.LoadAsync(db, order, cancellationToken) : null;
        var orderLineItemsById = (order.LineItems ?? []).ToDictionary(li => li.Id);
        foreach (var shipment in preparingShipments)
        {
            // Atomically claim the Preparing/ReadyForPickup -> Cancelled shipment transition in SQL so concurrent cross-node
            // cancellations or shipping/pickup transitions cannot double-reverse allocated stock.
            var newRowVersion = Guid.NewGuid().ToByteArray();
            var claimedShipment = await db.Shipments
                .Where(s => s.Id == shipment.Id &&
                            (s.Status == ShipmentStatus.Preparing || s.Status == ShipmentStatus.ReadyForPickup))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.Status, ShipmentStatus.Cancelled)
                    .SetProperty(s => s.RowVersion, newRowVersion),
                    cancellationToken);

            if (claimedShipment == 0)
            {
                continue;
            }

            shipment.Status = ShipmentStatus.Cancelled;
            shipment.RowVersion = newRowVersion;
            var shipmentEntry = db.Entry(shipment);
            if (shipmentEntry.State != EntityState.Detached)
            {
                shipmentEntry.Property(s => s.Status).OriginalValue = ShipmentStatus.Cancelled;
                shipmentEntry.Property(s => s.Status).IsModified = false;
                shipmentEntry.Property(s => s.RowVersion).OriginalValue = newRowVersion;
                shipmentEntry.Property(s => s.RowVersion).IsModified = false;
            }
            cancelledShipmentIds.Add(shipment.Id);

            var warehouseId = shipment.WarehouseId != Guid.Empty ? shipment.WarehouseId : order.WarehouseId;
            if (warehouseId == Guid.Empty)
            {
                continue;
            }

            if (goods != null)
            {
                var (reserved, free) = ShipmentStock.TakeBack(goods, order, shipment);
                pendingStockReversals.AddRange(reserved.Concat(free).Select(item =>
                    new StockReversalItem(item.ProductId, warehouseId, item.Quantity, shipment.Id, item.LineId)));
                goods = goods.Refresh();
                continue;
            }

            HashSet<Guid>? unallocatedLineIds = null;
            if (shipment.ExtendedData != null &&
                shipment.ExtendedData.TryGetValue("Merchello:UnallocatedLineItemIds", out var rawUnalloc))
            {
                var unallocJson = rawUnalloc?.UnwrapJsonElement()?.ToString();
                if (!string.IsNullOrWhiteSpace(unallocJson))
                {
                    try
                    {
                        unallocatedLineIds = JsonSerializer.Deserialize<HashSet<Guid>>(unallocJson);
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed marker
                    }
                }
            }

            // Honor explicit exploded-bundle component allocations stamped by 3PL fulfilment webhooks
            // so partial/exploded bundle Preparing shipments reverse component stock accurately.
            var explodedBundleLineItemIds = new HashSet<Guid>();
            var shipmentExplodedComponents = TryParseShipmentExplodedBundleComponents(shipment.ExtendedData);
            if (shipmentExplodedComponents != null)
            {
                foreach (var (bundleLineItemId, compMap) in shipmentExplodedComponents)
                {
                    if (compMap == null || compMap.Count == 0)
                    {
                        continue;
                    }

                    explodedBundleLineItemIds.Add(bundleLineItemId);
                    if (unallocatedLineIds?.Contains(bundleLineItemId) == true)
                    {
                        continue;
                    }
                    foreach (var (componentProductId, compQty) in compMap)
                    {
                        if (componentProductId == Guid.Empty || compQty <= 0)
                        {
                            continue;
                        }

                        pendingStockReversals.Add(new StockReversalItem(
                            componentProductId,
                            warehouseId,
                            compQty,
                            shipment.Id,
                            bundleLineItemId));
                    }
                }
            }

            foreach (var sli in (shipment.LineItems ?? []).Where(li => li.Quantity > 0 && !IsDigitalLineItem(li)))
            {
                if (explodedBundleLineItemIds.Contains(sli.Id) || unallocatedLineIds?.Contains(sli.Id) == true)
                {
                    continue;
                }

                // Also honor exploded-bundle component metadata attached directly to a shipment line item or source order line item
                var lineExplodedComponents = TryParseLineItemExplodedBundleComponents(sli.ExtendedData, sli.Quantity);
                if (lineExplodedComponents.Count == 0 &&
                    orderLineItemsById.TryGetValue(sli.Id, out var sourceForExploded))
                {
                    lineExplodedComponents = TryParseLineItemExplodedBundleComponents(sourceForExploded.ExtendedData, sli.Quantity);
                }

                if (lineExplodedComponents.Count > 0)
                {
                    foreach (var (componentProductId, compQty) in lineExplodedComponents)
                    {
                        pendingStockReversals.Add(new StockReversalItem(
                            componentProductId,
                            warehouseId,
                            compQty,
                            shipment.Id,
                            sli.Id));
                    }

                    continue;
                }

                var productId = sli.ProductId;
                if (!productId.HasValue && orderLineItemsById.TryGetValue(sli.Id, out var sourceLineItem))
                {
                    productId = sourceLineItem.ProductId;
                }

                if (!productId.HasValue)
                {
                    continue;
                }

                pendingStockReversals.Add(new StockReversalItem(
                    productId.Value,
                    warehouseId,
                    sli.Quantity,
                    shipment.Id,
                    sli.Id));
            }
        }

        return cancelledShipmentIds;
    }

    private async Task ReverseStockItemsOutsideScopeAsync(
        List<StockReversalItem> pendingStockReversals,
        string operationName,
        CancellationToken cancellationToken)
    {
        foreach (var reversal in pendingStockReversals)
        {
            var reverseResult = await inventoryService.ReverseAllocationAsync(
                reversal.ProductId,
                reversal.WarehouseId,
                reversal.Quantity,
                cancellationToken);

            if (!reverseResult.ResultObject)
            {
                logger.LogWarning(
                    "Failed to reverse allocated stock for shipment {ShipmentId} line item {LineItemId} on {Operation}",
                    reversal.ShipmentId,
                    reversal.LineItemId,
                    operationName);
            }
        }
    }

    private static Task ReleaseBulkCouponCodesForInvoicesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> invoiceIds,
        CancellationToken cancellationToken) =>
        DiscountService.ReleaseBulkCouponCodesForInvoicesAsync(db, invoiceIds, cancellationToken);

    /// <summary>
    /// Validates that basket line items match invoice order line items.
    /// Groups by (ProductId, Sku) summing quantities before comparing so multi-warehouse split orders match.
    /// </summary>
    private static bool BasketMatchesInvoice(Basket basket, Invoice invoice, bool isBasketTaxExempt)
    {
        if (!string.IsNullOrWhiteSpace(basket.Currency) &&
            !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
            !string.Equals(basket.Currency, invoice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var basketProductQuantities = basket.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon)
            .GroupBy(li => (li.LineItemType, li.ProductId, Sku: (li.Sku ?? string.Empty).ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Sum(li => li.Quantity));

        var allInvoiceLineItems = (invoice.Orders ?? [])
            .SelectMany(o => o.LineItems ?? [])
            .ToList();

        var invoiceProductQuantities = allInvoiceLineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon)
            .GroupBy(li => (li.LineItemType, li.ProductId, Sku: (li.Sku ?? string.Empty).ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Sum(li => li.Quantity));

        if (basketProductQuantities.Count != invoiceProductQuantities.Count)
        {
            return false;
        }

        foreach (var (key, basketQuantity) in basketProductQuantities)
        {
            if (!invoiceProductQuantities.TryGetValue(key, out var invoiceQuantity) ||
                basketQuantity != invoiceQuantity)
            {
                return false;
            }
        }

        // Compare discount counts
        var basketDiscountCount = basket.LineItems.Count(li => li.LineItemType == LineItemType.Discount);
        var invoiceDiscountCount = allInvoiceLineItems.Count(li => li.LineItemType == LineItemType.Discount);
        if (basketDiscountCount != invoiceDiscountCount)
        {
            return false;
        }

        // Compare tax-exemption state
        if (isBasketTaxExempt != IsInvoiceTaxExempt(invoice))
        {
            return false;
        }

        // Compare line prices, discount, shipping, tax, payment fee and total in store currency
        if (!BasketInvoiceAmountComparer.AmountsMatch(basket, invoice))
        {
            return false;
        }

        // Compare populated billing and shipping address fields so edits within the same country invalidate reuse
        if (!BasketAddressMatchesInvoiceAddress(basket.BillingAddress, invoice.BillingAddress) ||
            !BasketAddressMatchesInvoiceAddress(basket.ShippingAddress, invoice.ShippingAddress))
        {
            return false;
        }

        return true;
    }

    private static bool BasketAddressMatchesInvoiceAddress(Address? basketAddress, Address? invoiceAddress)
    {
        if (basketAddress == null)
        {
            return true;
        }

        static bool FieldMatches(string? basketValue, string? invoiceValue)
        {
            var normalizedBasket = basketValue?.Trim();
            if (string.IsNullOrEmpty(normalizedBasket))
            {
                return true;
            }

            var normalizedInvoice = invoiceValue?.Trim();
            return string.Equals(normalizedBasket, normalizedInvoice, StringComparison.OrdinalIgnoreCase);
        }

        return FieldMatches(basketAddress.Email, invoiceAddress?.Email) &&
               FieldMatches(basketAddress.Name, invoiceAddress?.Name) &&
               FieldMatches(basketAddress.AddressOne, invoiceAddress?.AddressOne) &&
               FieldMatches(basketAddress.AddressTwo, invoiceAddress?.AddressTwo) &&
               FieldMatches(basketAddress.TownCity, invoiceAddress?.TownCity) &&
               FieldMatches(basketAddress.PostalCode, invoiceAddress?.PostalCode) &&
               FieldMatches(basketAddress.CountryCode, invoiceAddress?.CountryCode) &&
               FieldMatches(basketAddress.CountyState?.RegionCode, invoiceAddress?.CountyState?.RegionCode);
    }

    private static bool ResolveInvoiceShippingPricesIncludeTax(Invoice invoice, MerchelloSettings effectiveSettings)
    {
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var rawVal))
        {
            var unwrapped = rawVal?.UnwrapJsonElement();
            if (unwrapped is bool b)
            {
                return b;
            }

            if (unwrapped != null && bool.TryParse(unwrapped.ToString(), out var parsed))
            {
                return parsed;
            }
        }

        return effectiveSettings.ShippingPricesIncludeTax;
    }

    /// <inheritdoc />
    public async Task<bool> IsCustomUploadTokenInActiveStoreAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var normalized = token.Trim();
        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.LineItems
                .AsNoTracking()
                .Where(li =>
                    li.Order != null &&
                    li.Order.Invoice != null &&
                    !li.Order.Invoice.IsDeleted &&
                    li.CustomPropertiesJson != null &&
                    li.CustomPropertiesJson.Contains(normalized))
                .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                .AnyAsync(cancellationToken));
        scope.Complete();
        return exists;
    }

    /// <inheritdoc />
    public async Task<Guid?> GetInvoiceIdForShipmentAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default)
    {
        if (shipmentId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoiceId = await scope.ExecuteWithContextAsync(async db =>
            await db.Shipments
                .AsNoTracking()
                .Where(s => s.Id == shipmentId && s.Order != null && s.Order.Invoice != null && !s.Order.Invoice.IsDeleted)
                .Select(s => (Guid?)s.Order.InvoiceId)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return invoiceId;
    }

    /// <summary>
    /// Checks if an invoice has any successful payments.
    /// </summary>
    private decimal ConvertFromPresentmentToStore(
        decimal presentmentAmount,
        ExchangeRateQuote? pricingQuote,
        string storeCurrency) =>
        pricingQuote is { Rate: > 0m }
            ? currencyService.Round(presentmentAmount * pricingQuote.Rate, storeCurrency)
            : currencyService.Round(presentmentAmount, storeCurrency);

    private List<TaxableLineItem> StripEmbeddedHomeVatFromTaxableLineItems(
        List<TaxableLineItem> items,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        string currencyCode)
    {
        var stripped = new List<TaxableLineItem>(items.Count);
        foreach (var item in items)
        {
            var unitAmount = item.Amount;
            if (item.IsTaxable && item.PricesIncludeTax != false && unitAmount > 0m)
            {
                decimal? rate = null;
                if (item.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    rate = groupRate;
                }
                else if (homeTaxRate is > 0m)
                {
                    rate = homeTaxRate.Value;
                }

                if (rate is > 0m)
                {
                    unitAmount = currencyService.Round(unitAmount / (1m + (rate.Value / 100m)), currencyCode);
                }
            }

            stripped.Add(new TaxableLineItem
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                Name = item.Name,
                Amount = unitAmount,
                Quantity = item.Quantity,
                TaxGroupId = item.TaxGroupId,
                TaxCode = item.TaxCode,
                IsTaxable = item.IsTaxable,
                PricesIncludeTax = false
            });
        }

        return stripped;
    }

    private static decimal ResolveEffectiveHomeShippingRate(
        List<LineItem> lineItems,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        bool pricesIncludeTax)
    {
        if (homeTaxRate.HasValue)
        {
            return Math.Max(0m, homeTaxRate.Value);
        }

        if (homeTaxRatesByGroup == null || homeTaxRatesByGroup.Count == 0)
        {
            return 0m;
        }

        var sellable = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable && li.TaxGroupId.HasValue && homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupRate)
                ? Math.Max(0m, groupRate)
                : 0m;
            var weight = li.GetPricesIncludeTax(pricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m ? weightedRateSum / totalWeight : 0m;
    }

    private static bool HasSuccessfulPayment(ICollection<Payment>? payments)
    {
        if (payments == null || payments.Count == 0)
            return false;

        return payments.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment);
    }
}
