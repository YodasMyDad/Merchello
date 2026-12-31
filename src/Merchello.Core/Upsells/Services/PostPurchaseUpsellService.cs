using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Manages post-purchase upsell flows: initialization, previewing, adding items,
/// charging saved payment methods, and releasing fulfillment holds.
/// </summary>
public class PostPurchaseUpsellService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    IInvoiceEditService invoiceEditService,
    LineItemFactory lineItemFactory,
    BasketFactory basketFactory,
    ISavedPaymentMethodService savedPaymentMethodService,
    IPaymentService paymentService,
    IPaymentProviderManager paymentProviderManager,
    IUpsellEngine upsellEngine,
    IUpsellAnalyticsService analyticsService,
    ICurrencyService currencyService,
    IShippingService shippingService,
    IOrderGroupingStrategyResolver strategyResolver,
    IUpsellContextBuilder upsellContextBuilder,
    IInventoryService inventoryService,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptions<UpsellSettings> upsellSettings,
    ILogger<PostPurchaseUpsellService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDigitalProductService? digitalProductService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IFulfilmentSubmissionService? fulfilmentSubmissionService = null,
    ITaxProviderManager? taxProviderManager = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ITaxService? taxService = null,
    IStorefrontContextService? storefrontContextService = null) : IPostPurchaseUpsellService
{
    private readonly MerchelloSettings _storeSettings = merchelloSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private const string PostPurchaseEligibleKey = PostPurchaseInvoiceState.EligibleKey;
    internal const string PostPurchaseWindowStartKey = "PostPurchaseWindowStartUtc";
    internal const string PostPurchaseWindowEndsKey = "PostPurchaseWindowEndsUtc";
    internal const string PostPurchaseProviderAliasKey = "PostPurchaseProviderAlias";
    internal const string PostPurchaseSavedMethodIdKey = "PostPurchaseSavedMethodId";
    internal const string PostPurchasePendingVaultProviderKey = "PostPurchasePendingVaultProvider";
    private const string PendingChargeMessage =
        "The payment for your extra item is still being processed. We will add the item to your order once it goes through. Please do not pay again.";

    private const string TaxUnknownMessage =
        "The tax on this item cannot be worked out right now. You have not been charged. Please try again in a few minutes.";

    private const string OrderChangedMessage =
        "Your order was changed a moment ago. You have not been charged. Please try again.";

    private static readonly Regex HtmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<Guid, InvoiceLockEntry> InvoiceLocks = new();
    private static readonly Lock InvoiceLockTableGuard = new();

    private sealed class InvoiceLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class InvoiceLockLease(Guid invoiceId, InvoiceLockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: true);
            }
        }
    }

    public async Task<OperationResult<bool>> InitializePostPurchaseAsync(
        InitializePostPurchaseParameters parameters,
        CancellationToken ct = default)
    {
        var settings = upsellSettings.Value;
        if (!settings.EnablePostPurchase)
            return OperationResult<bool>.Fail("Post-purchase upsells are disabled.");

        using var invoiceLock = await AcquireInvoiceLockAsync(parameters.InvoiceId, ct);

        var invoice = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct);
        if (invoice == null)
            return OperationResult<bool>.Fail("Invoice not found.");

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        if (invoice.IsDeleted || invoice.IsCancelled)
            return OperationResult<bool>.Fail("Post-purchase upsells cannot be initialized for a cancelled or deleted invoice.");

        // Guest checkout — no saved methods possible
        if (invoice.CustomerId == Guid.Empty)
            return OperationResult<bool>.Fail("Post-purchase upsells require an authenticated customer.");

        // This payment may be the one a pending post-purchase charge was waiting for. Never open another window over it.
        if (PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) != null)
        {
            await TrySettlePendingChargeAsync(invoice);
            return OperationResult<bool>.Ok(false);
        }

        if (IsFlaggedForManualReview(invoice))
            return OperationResult<bool>.Ok(false);

        // Ensure invoice can actually be edited later (rejects mixed completed/shipped + pending orders, active shipments, missing FX rate)
        var (canEdit, _) = CanEditInvoiceForPostPurchase(invoice);
        if (!canEdit || await IsHeldBySomeoneElseAsync(invoice, ct))
            return OperationResult<bool>.Ok(false);

        // Exclude already completed/shipped/cancelled orders and orders already submitted to a 3PL
        var holdableOrders = (invoice.Orders ?? [])
            .Where(o =>
                o.Status is not (OrderStatus.Completed or OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Cancelled) &&
                string.IsNullOrWhiteSpace(o.FulfilmentProviderReference))
            .ToList();

        if (holdableOrders.Count == 0)
            return OperationResult<bool>.Ok(false);

        // Verify provider supports vaulting
        var provider = await paymentProviderManager.GetProviderAsync(
            parameters.ProviderAlias, requireEnabled: false, ct);

        if (provider?.Metadata.SupportsVaultedPayments != true ||
            provider.Setting?.IsVaultingEnabled != true)
        {
            return OperationResult<bool>.Fail("Payment provider does not support vaulted payments.");
        }

        var isPendingVault = IsPendingVaultForProvider(invoice, parameters.ProviderAlias);

        // Find and validate saved payment method (provider match + non-expired)
        SavedPaymentMethod? savedMethod = null;
        if (parameters.SavedPaymentMethodId.HasValue)
        {
            savedMethod = await savedPaymentMethodService.GetPaymentMethodAsync(
                parameters.SavedPaymentMethodId.Value, ct);

            if (savedMethod == null)
                return OperationResult<bool>.Fail("No saved payment method found.");

            if (savedMethod.CustomerId != invoice.CustomerId)
                return OperationResult<bool>.Fail("Saved payment method does not belong to this customer.");

            if (!string.Equals(savedMethod.ProviderAlias, parameters.ProviderAlias, StringComparison.OrdinalIgnoreCase))
                return OperationResult<bool>.Fail("Saved payment method does not match the checkout payment provider.");

            if (IsExpired(savedMethod.ExpiryMonth, savedMethod.ExpiryYear))
                return OperationResult<bool>.Fail("Saved payment method has expired.");
        }
        else if (!isPendingVault)
        {
            // The cards of the account are for its holder, not for anybody who types the address
            if (OrderPlacedWithoutAccount.IsMarked(invoice))
                return OperationResult<bool>.Fail("The account holder did not place this order.");

            var defaultMethod = await savedPaymentMethodService.GetDefaultPaymentMethodAsync(
                invoice.CustomerId, ct);

            if (IsUsableSavedMethodForProvider(defaultMethod, invoice.CustomerId, parameters.ProviderAlias))
            {
                savedMethod = defaultMethod;
            }
            else
            {
                var customerMethods = await savedPaymentMethodService.GetCustomerPaymentMethodsAsync(
                    invoice.CustomerId, ct);
                savedMethod = customerMethods.FirstOrDefault(m =>
                    IsUsableSavedMethodForProvider(m, invoice.CustomerId, parameters.ProviderAlias));
            }

            if (savedMethod == null)
                return OperationResult<bool>.Fail("No valid saved payment method found for this payment provider.");
        }

        // If already eligible and window is still active, update bound method if a specific newly-vaulted/selected card was provided
        if (TryGetPostPurchaseWindowEnd(invoice, out var existingWindowEnd) &&
            existingWindowEnd > DateTime.UtcNow &&
            IsPostPurchaseEligibleFlagSet(invoice))
        {
            if (parameters.SavedPaymentMethodId.HasValue && savedMethod != null)
            {
                await UpdateInvoiceExtendedDataAsync(parameters.InvoiceId, data =>
                {
                    data[PostPurchaseProviderAliasKey] = parameters.ProviderAlias;
                    data[PostPurchaseSavedMethodIdKey] = savedMethod.Id.ToString();
                    data.Remove(PostPurchasePendingVaultProviderKey);
                }, ct);
            }

            return OperationResult<bool>.Ok(true);
        }

        // Check for active PostPurchase upsell rules with at least one eligible product (confirmation location)
        var context = await BuildUpsellContextAsync(invoice, UpsellDisplayLocation.Confirmation, ct);
        if (context == null)
            return OperationResult<bool>.Ok(false);

        var suggestions = await upsellEngine.GetSuggestionsForLocationAsync(
            context,
            UpsellDisplayLocation.Confirmation,
            ct);
        var postPurchaseSuggestions = await FilterEligiblePostPurchaseSuggestionsAsync(
            suggestions.Where(s => s.CheckoutMode == CheckoutUpsellMode.PostPurchase).ToList(),
            ct);

        if (postPurchaseSuggestions.Count == 0)
            return OperationResult<bool>.Ok(false);

        // Record which orders this window is about to hold BEFORE holding them. Only recorded orders are ever released,
        // and if the process stops part-way the background job can still find and release them.
        var ordersToHold = holdableOrders.Where(o => o.Status != OrderStatus.OnHold).ToList();
        var now = DateTime.UtcNow;
        var windowEnd = now.AddMinutes(settings.PostPurchaseFulfillmentHoldMinutes);

        await UpdateInvoiceExtendedDataAsync(parameters.InvoiceId, data =>
        {
            data[PostPurchaseWindowStartKey] = now.ToString("O");
            data[PostPurchaseWindowEndsKey] = windowEnd.ToString("O");
            data[PostPurchaseProviderAliasKey] = parameters.ProviderAlias;
            if (savedMethod != null)
            {
                data[PostPurchaseEligibleKey] = true;
                data[PostPurchaseSavedMethodIdKey] = savedMethod.Id.ToString();
                data.Remove(PostPurchasePendingVaultProviderKey);
            }
            else
            {
                // Left over from an earlier window that ended before this payment.
                data.Remove(PostPurchaseEligibleKey);
                data.Remove(PostPurchaseSavedMethodIdKey);
            }

            var heldOrders = PostPurchaseInvoiceState.ReadHeldOrders(data);
            foreach (var order in ordersToHold)
            {
                heldOrders[order.Id] = order.Status;
            }

            PostPurchaseInvoiceState.WriteHeldOrders(data, heldOrders);
        }, ct);

        foreach (var order in ordersToHold)
        {
            var statusResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = order.Id,
                NewStatus = OrderStatus.OnHold,
                ExpectedCurrentStatus = order.Status,
                InternalReason = "Post-purchase upsell window active",
                RequestedBy = OrderHoldOwner.PostPurchase,
            }, ct);

            if (statusResult.Success && statusResult.ResultObject)
                continue;

            // Roll back any orders already placed OnHold. If that fails too, the job releases them when the window ends.
            var currentInvoice = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct) ?? invoice;
            var rollback = await ReleaseHoldAsync(currentInvoice, ct, "Post-purchase hold initialization rolled back");
            if (rollback.Completed)
            {
                await ClearPostPurchaseMetadataAsync(parameters.InvoiceId, ct);
            }

            return OperationResult<bool>.Fail(
                statusResult.Messages.FirstOrDefault()?.Message
                ?? "Unable to place order on hold for post-purchase upsells.");
        }

        return OperationResult<bool>.Ok(savedMethod != null);
    }

    public async Task PreparePendingVaultAsync(
        Guid invoiceId,
        string providerAlias,
        CancellationToken ct = default)
    {
        if (!upsellSettings.Value.EnablePostPurchase || string.IsNullOrWhiteSpace(providerAlias))
            return;

        await UpdateInvoiceExtendedDataAsync(invoiceId, data =>
        {
            data[PostPurchasePendingVaultProviderKey] = providerAlias;
        }, ct);
    }

    public async Task ClearPendingVaultAsync(
        Guid invoiceId,
        bool releaseProvisionalHold = true,
        CancellationToken ct = default)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, CancellationToken.None);

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, CancellationToken.None);
        if (invoice == null)
            return;

        var hasPendingMarker = invoice.ExtendedData.ContainsKey(PostPurchasePendingVaultProviderKey);
        var isEligible = IsPostPurchaseEligibleFlagSet(invoice);

        if (releaseProvisionalHold && hasPendingMarker && !isEligible && !IsFlaggedForManualReview(invoice))
        {
            var release = await ReleaseHoldAsync(invoice, CancellationToken.None);
            if (release.Completed)
            {
                await ClearPostPurchaseMetadataAsync(invoiceId, CancellationToken.None);
                return;
            }
        }

        if (hasPendingMarker)
        {
            await UpdateInvoiceExtendedDataAsync(invoiceId, data =>
            {
                data.Remove(PostPurchasePendingVaultProviderKey);
            }, CancellationToken.None);
        }
    }

    public async Task<PostPurchaseUpsellsDto?> GetAvailableUpsellsAsync(
        Guid invoiceId,
        CancellationToken ct = default)
    {
        if (!upsellSettings.Value.EnablePostPurchase)
            return null;

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
            return null;

        // Guest checkout — no saved methods
        if (invoice.CustomerId == Guid.Empty)
            return null;

        // Check window eligibility
        if (!invoice.ExtendedData.TryGetValue(PostPurchaseEligibleKey, out var eligible) ||
            !Convert.ToBoolean(eligible.UnwrapJsonElement()))
        {
            return null;
        }

        var windowExpired = false;
        var timeRemaining = 0;

        if (TryGetPostPurchaseWindowEnd(invoice, out var endsAt))
        {
            var remaining = endsAt - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                windowExpired = true;
            }
            else
            {
                timeRemaining = (int)remaining.TotalSeconds;
            }
        }
        else
        {
            windowExpired = true;
        }

        if (windowExpired)
        {
            await ReleaseHoldIfEligibleUnderLockAsync(invoice.Id, ct);

            return new PostPurchaseUpsellsDto
            {
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                Suggestions = [],
                SavedPaymentMethod = null,
                TimeRemainingSeconds = 0,
                WindowExpired = true
            };
        }

        if (await IsHeldBySomeoneElseAsync(invoice, ct))
        {
            await ReleaseHoldIfEligibleUnderLockAsync(invoice.Id, ct);
            return null;
        }

        // Get saved payment method
        StorefrontSavedMethodDto? savedMethodDto = null;
        if (invoice.ExtendedData.TryGetValue(PostPurchaseSavedMethodIdKey, out var methodIdStr) &&
            Guid.TryParse(methodIdStr?.UnwrapJsonElement()?.ToString(), out var methodId))
        {
            var savedMethod = await savedPaymentMethodService.GetPaymentMethodAsync(methodId, ct);
            if (savedMethod != null && savedMethod.CustomerId == invoice.CustomerId && !IsExpired(savedMethod.ExpiryMonth, savedMethod.ExpiryYear))
                savedMethodDto = MapToStorefrontDto(savedMethod);
        }

        if (savedMethodDto == null)
            return null;

        // Get suggestions for confirmation location
        var context = await BuildUpsellContextAsync(invoice, UpsellDisplayLocation.Confirmation, ct);
        if (context == null)
        {
            await ReleaseHoldIfEligibleUnderLockAsync(invoice.Id, ct);
            return null;
        }

        var suggestions = await upsellEngine.GetSuggestionsForLocationAsync(
            context,
            UpsellDisplayLocation.Confirmation,
            ct);
        var postPurchaseSuggestions = await FilterEligiblePostPurchaseSuggestionsAsync(
            suggestions.Where(s => s.CheckoutMode == CheckoutUpsellMode.PostPurchase).ToList(),
            ct);

        if (postPurchaseSuggestions.Count == 0)
        {
            await ReleaseHoldIfEligibleUnderLockAsync(invoice.Id, ct);
            return null;
        }

        var suggestionDtos = postPurchaseSuggestions.Select(MapSuggestionToDto).ToList();

        return new PostPurchaseUpsellsDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            Suggestions = suggestionDtos,
            SavedPaymentMethod = savedMethodDto,
            TimeRemainingSeconds = timeRemaining,
            WindowExpired = windowExpired,
        };
    }

    public async Task<PostPurchasePreviewDto?> PreviewAddToOrderAsync(
        PreviewPostPurchaseParameters parameters,
        CancellationToken ct = default)
    {
        if (!await IsPostPurchaseWindowValidAsync(parameters.InvoiceId, ct))
            return null;

        var invoice = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct);
        if (invoice == null)
            return null;

        if (!HasValidMultiCurrencyExchangeRate(invoice))
            return null;

        var (editRequest, product, unavailableReason) = await BuildEditRequestAsync(
            invoice,
            parameters.ProductId,
            parameters.Quantity,
            parameters.Addons,
            ct);

        if (editRequest == null || product == null)
        {
            return new PostPurchasePreviewDto
            {
                ProductId = parameters.ProductId,
                ProductName = product?.ProductRoot?.RootName ?? product?.Name ?? "Product",
                Quantity = parameters.Quantity,
                CurrencyCode = invoice.CurrencyCode,
                CurrencySymbol = invoice.CurrencySymbol,
                IsAvailable = false,
                UnavailableReason = unavailableReason ?? "Product is unavailable."
            };
        }

        var preview = await invoiceEditService.PreviewInvoiceEditAsync(
            parameters.InvoiceId, editRequest, ct);

        if (preview == null)
            return null;

        var blockingWarning = GetBlockingPreviewWarning(preview);
        if (blockingWarning != null)
        {
            return new PostPurchasePreviewDto
            {
                ProductId = parameters.ProductId,
                ProductName = product.ProductRoot?.RootName ?? product.Name ?? "Product",
                Quantity = parameters.Quantity,
                CurrencyCode = invoice.CurrencyCode,
                CurrencySymbol = invoice.CurrencySymbol,
                IsAvailable = false,
                UnavailableReason = blockingWarning,
                CanRetry = blockingWarning == TaxUnknownMessage
            };
        }

        var currentShipping = invoice.Orders?.Sum(o => o.ShippingCost) ?? 0m;
        var currentDiscount = Math.Max(0m, invoice.Discount);

        // Calculate amounts from preview delta vs current invoice (using preview.Total so order-level discounts are honored)
        var subTotalDelta = currencyService.Round(preview.SubTotal - invoice.SubTotal, invoice.CurrencyCode);
        var discountDelta = currencyService.Round(Math.Max(0m, preview.DiscountTotal - currentDiscount), invoice.CurrencyCode);
        var taxDelta = currencyService.Round(preview.Tax - invoice.Tax, invoice.CurrencyCode);
        var shippingDelta = currencyService.Round(Math.Max(0m, preview.ShippingTotal - currentShipping), invoice.CurrencyCode);
        var totalDelta = currencyService.Round(Math.Max(0m, preview.Total - invoice.Total), invoice.CurrencyCode);

        var effectiveSettings = await GetEffectiveStoreSettingsAsync(ct);
        var priceIncludesTax = effectiveSettings.DisplayPricesIncTax || preview.PricesIncludeTax;
        var shippingIncludesTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, effectiveSettings);

        var shippingTaxDelta = await EstimateShippingTaxDeltaAsync(invoice, shippingDelta, taxDelta, shippingIncludesTax, ct);
        var productTaxDelta = currencyService.Round(Math.Max(0m, taxDelta - shippingTaxDelta), invoice.CurrencyCode);

        var isFirstWithTax = preview.PricesIncludeTax != invoice.PricesIncludeTax;
        if (isFirstWithTax)
        {
            // The added product is the first with a price that includes tax, so the invoice's subtotal and discount are
            // now counted with tax and cannot be compared with the old ones.
            discountDelta = 0m;
        }

        // Work back from the change in total. Also when the tax of the destination replaces the home tax in the price: the
        // subtotal of the invoice still holds the home tax, and the customer pays the other.
        if (isFirstWithTax ||
            (preview.PricesIncludeTax && effectiveSettings.ReplacesHomeTax(invoice.ShippingAddress?.CountryCode)))
        {
            subTotalDelta = currencyService.Round(
                Math.Max(0m, totalDelta - shippingDelta - (shippingIncludesTax ? 0m : shippingTaxDelta) + discountDelta),
                invoice.CurrencyCode);
        }

        // Under gross pricing (preview.PricesIncludeTax), subTotalDelta already includes VAT (never add productTaxDelta again).
        // Under B2B tax-exempt gross pricing, reflect the net payable product delta rather than raw unstripped gross.
        var isInvoiceTaxExempt = invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var rawEx) &&
                                 bool.TryParse(rawEx.UnwrapJsonElement()?.ToString(), out var parsedEx) &&
                                 parsedEx;
        decimal displaySubTotal;
        if (preview.PricesIncludeTax)
        {
            displaySubTotal = isInvoiceTaxExempt
                ? currencyService.Round(Math.Max(0m, totalDelta - shippingDelta + discountDelta), invoice.CurrencyCode)
                : subTotalDelta;
        }
        else
        {
            displaySubTotal = effectiveSettings.DisplayPricesIncTax && !isInvoiceTaxExempt
                ? subTotalDelta + productTaxDelta
                : subTotalDelta;
        }

        var displayShippingDelta = effectiveSettings.DisplayPricesIncTax && !shippingIncludesTax && !isInvoiceTaxExempt
            ? shippingDelta + shippingTaxDelta
            : shippingDelta;
        var displayUnitPrice = parameters.Quantity > 0 ? displaySubTotal / parameters.Quantity : displaySubTotal;

        var netProductBase = preview.PricesIncludeTax
            ? Math.Max(0m, subTotalDelta - discountDelta - productTaxDelta)
            : Math.Max(0m, subTotalDelta - discountDelta);
        var taxRateBase = netProductBase > 0m ? netProductBase : Math.Max(0m, subTotalDelta - (preview.PricesIncludeTax ? productTaxDelta : 0m));
        var taxRate = await GetAddedTaxRateAsync(invoice, product, taxRateBase, productTaxDelta, effectiveSettings, ct);
        var taxLabel = taxDelta > 0
            ? priceIncludesTax ? "inc tax" : "plus tax"
            : null;

        return new PostPurchasePreviewDto
        {
            ProductId = parameters.ProductId,
            ProductName = product.ProductRoot?.RootName ?? product.Name ?? "Product",
            Quantity = parameters.Quantity,
            UnitPrice = currencyService.Round(displayUnitPrice, invoice.CurrencyCode),
            SubTotal = currencyService.Round(displaySubTotal, invoice.CurrencyCode),
            DiscountDelta = discountDelta,
            TaxAmount = taxDelta,
            ShippingDelta = currencyService.Round(displayShippingDelta, invoice.CurrencyCode),
            Total = totalDelta,
            UnitPriceInStoreCurrency = ConvertPresentmentToStoreCurrency(
                invoice,
                parameters.Quantity > 0 ? netProductBase / parameters.Quantity : netProductBase,
                effectiveSettings.StoreCurrencyCode),
            SubTotalInStoreCurrency = ConvertPresentmentToStoreCurrency(invoice, subTotalDelta, effectiveSettings.StoreCurrencyCode),
            TotalInStoreCurrency = ConvertPresentmentToStoreCurrency(invoice, totalDelta, effectiveSettings.StoreCurrencyCode),
            FormattedUnitPrice = FormatAsInOffer(displayUnitPrice, invoice.CurrencyCode),
            FormattedSubTotal = FormatAsInOffer(displaySubTotal, invoice.CurrencyCode),
            FormattedDiscountDelta = FormatAsInOffer(discountDelta, invoice.CurrencyCode),
            FormattedTaxAmount = FormatAsInOffer(taxDelta, invoice.CurrencyCode),
            FormattedShippingDelta = FormatAsInOffer(displayShippingDelta, invoice.CurrencyCode),
            FormattedTotal = FormatAsInOffer(totalDelta, invoice.CurrencyCode),
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            PriceIncludesTax = priceIncludesTax,
            TaxLabel = taxLabel,
            TaxRate = taxRate,
            IsAvailable = true
        };
    }

    /// <summary>The offer page shows these amounts next to the product prices, which the upsell engine writes like the shop does.</summary>
    private string FormatAsInOffer(decimal amount, string currencyCode)
    {
        var currency = currencyService.GetCurrency(currencyCode);
        return currencyService.FormatWithSymbol(amount, currency.Symbol, currency.DecimalPlaces);
    }

    /// <summary>
    /// The tax rate of an added product. Both amounts are rounded, so 8.875% cannot be worked back from them: the rate of
    /// the product's tax group is used when it gives this tax. If not, for example with an external tax service or an extra
    /// in another tax group, the rate is worked back from the amounts.
    /// </summary>
    private async Task<decimal> GetAddedTaxRateAsync(
        Invoice invoice,
        Product product,
        decimal amountBeforeTax,
        decimal tax,
        MerchelloSettings settings,
        CancellationToken ct)
    {
        if (amountBeforeTax <= 0m || tax <= 0m)
        {
            return 0m;
        }

        if (taxService != null &&
            product.ProductRoot?.TaxGroupId is { } taxGroupId &&
            invoice.ShippingAddress?.CountryCode is { Length: > 0 } countryCode)
        {
            var rate = await taxService.GetApplicableRateAsync(taxGroupId, countryCode, invoice.ShippingAddress.CountyState?.RegionCode, ct);
            var smallestUnit = 1m / (decimal)Math.Pow(10, currencyService.GetCurrency(invoice.CurrencyCode).DecimalPlaces);
            if (Math.Abs((amountBeforeTax * rate / 100m) - tax) < smallestUnit)
            {
                return rate;
            }
        }

        return Math.Round(tax / amountBeforeTax * 100m, 4, settings.DefaultRounding);
    }

    public async Task<OperationResult<PostPurchaseResultDto>> AddToOrderAsync(
        AddPostPurchaseUpsellParameters parameters,
        CancellationToken ct = default)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(parameters.InvoiceId, ct);

        var invoice = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct);
        if (invoice != null && PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) is { } earlierCharge)
            return PendingChargeResult(earlierCharge.TransactionId);

        if (!await IsPostPurchaseWindowValidAsync(parameters.InvoiceId, ct))
            return OperationResult<PostPurchaseResultDto>.Fail("Post-purchase window has expired.");

        if (invoice == null)
            return OperationResult<PostPurchaseResultDto>.Fail("Invoice not found.");

        if (!HasValidMultiCurrencyExchangeRate(invoice))
            return OperationResult<PostPurchaseResultDto>.Fail(
                "Cannot process post-purchase upsell for a multi-currency order without a locked pricing exchange rate.");

        var (canEdit, cannotEditReason) = CanEditInvoiceForPostPurchase(invoice);
        if (!canEdit)
            return OperationResult<PostPurchaseResultDto>.Fail(cannotEditReason ?? "This order can no longer be modified.");

        // Guest checkout — no saved methods
        if (invoice.CustomerId == Guid.Empty)
            return OperationResult<PostPurchaseResultDto>.Fail("Post-purchase upsells require an authenticated customer.");

        if (parameters.UpsellRuleId == Guid.Empty || parameters.ProductId == Guid.Empty)
            return OperationResult<PostPurchaseResultDto>.Fail("Invalid upsell offer.");

        // Verify requested UpsellRuleId and ProductId against eligible post-purchase offers for this invoice
        var upsellContext = await BuildUpsellContextAsync(invoice, UpsellDisplayLocation.Confirmation, ct);
        if (upsellContext == null)
            return OperationResult<PostPurchaseResultDto>.Fail("No eligible post-purchase offers found for this order.");

        var suggestions = await upsellEngine.GetSuggestionsForLocationAsync(
            upsellContext,
            UpsellDisplayLocation.Confirmation,
            ct);
        var matchingSuggestion = suggestions.FirstOrDefault(s =>
            s.CheckoutMode == CheckoutUpsellMode.PostPurchase &&
            s.UpsellRuleId == parameters.UpsellRuleId &&
            s.Products.Any(p =>
                p.ProductId == parameters.ProductId ||
                (p.Variants != null && p.Variants.Any(v => v.ProductId == parameters.ProductId))));

        if (matchingSuggestion == null)
            return OperationResult<PostPurchaseResultDto>.Fail("The requested upsell offer is not eligible for this order.");

        // Verify saved payment method
        var savedMethod = await savedPaymentMethodService.GetPaymentMethodAsync(
            parameters.SavedPaymentMethodId, ct);
        if (savedMethod == null)
            return OperationResult<PostPurchaseResultDto>.Fail("Saved payment method not found.");

        if (savedMethod.CustomerId != invoice.CustomerId)
            return OperationResult<PostPurchaseResultDto>.Fail("Saved payment method does not belong to this customer.");

        if (invoice.ExtendedData.TryGetValue(PostPurchaseProviderAliasKey, out var expectedProviderObj) &&
            !string.IsNullOrWhiteSpace(expectedProviderObj?.UnwrapJsonElement()?.ToString()) &&
            !string.Equals(savedMethod.ProviderAlias, expectedProviderObj.UnwrapJsonElement()!.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult<PostPurchaseResultDto>.Fail("Saved payment method does not match the checkout payment provider.");
        }

        if (IsExpired(savedMethod.ExpiryMonth, savedMethod.ExpiryYear))
            return OperationResult<PostPurchaseResultDto>.Fail("Payment method has expired.");

        var (editRequest, _, unavailableReason) = await BuildEditRequestAsync(
            invoice,
            parameters.ProductId,
            parameters.Quantity,
            parameters.Addons,
            ct);

        if (editRequest == null)
            return OperationResult<PostPurchaseResultDto>.Fail(unavailableReason ?? "Product is unavailable.");

        // Preview to get the charge amount and validate pre-charge gates
        var preview = await invoiceEditService.PreviewInvoiceEditAsync(
            parameters.InvoiceId,
            editRequest,
            ct);

        if (preview == null)
            return OperationResult<PostPurchaseResultDto>.Fail("Unable to preview order changes.");

        var blockingWarning = GetBlockingPreviewWarning(preview);
        if (blockingWarning != null)
            return OperationResult<PostPurchaseResultDto>.Fail(blockingWarning);

        // Use preview.Total - invoice.Total so order-level percentage discounts reduce the upsell charge accurately
        var chargeAmount = currencyService.Round(Math.Max(0m, preview.Total - invoice.Total), invoice.CurrencyCode);
        var subTotalDelta = currencyService.Round(Math.Max(0m, preview.SubTotal - invoice.SubTotal), invoice.CurrencyCode);
        var discountDelta = currencyService.Round(Math.Max(0m, preview.DiscountTotal - Math.Max(0m, invoice.Discount)), invoice.CurrencyCode);

        if (chargeAmount <= 0)
            return OperationResult<PostPurchaseResultDto>.Fail("Nothing to charge.");

        // A price or tax that went up while the offer was open. A lower amount is fine.
        if (chargeAmount > parameters.ShownTotal)
            return OperationResult<PostPurchaseResultDto>.Fail("The total has changed. You have not been charged.");

        // Staff can have edited the order since it was read above. Their change is never charged as part of the offer.
        if ((await invoiceService.GetInvoiceAsync(parameters.InvoiceId, ct))?.Total != invoice.Total)
            return OperationResult<PostPurchaseResultDto>.Fail(OrderChangedMessage);

        // Always use a server-deterministic bounded idempotency key (<= 51 chars) bound to saved method + charge amount
        // so double-clicks cannot trigger duplicate charges while remaining safe for SQL Server and external gateways.
        var rawIdempotencyInput = $"pp:{parameters.InvoiceId:N}:{parameters.UpsellRuleId:N}:{parameters.ProductId:N}:{parameters.Quantity}:{parameters.SavedPaymentMethodId:N}:{chargeAmount.ToString(CultureInfo.InvariantCulture)}";
        var idempotencyKey = $"pp:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawIdempotencyInput))).ToLowerInvariant()[..48]}";

        // Charge saved payment method
        var chargeStartedUtc = DateTime.UtcNow;
        var chargeResult = await savedPaymentMethodService.ChargeAsync(new ChargeSavedMethodParameters
        {
            InvoiceId = parameters.InvoiceId,
            SavedPaymentMethodId = parameters.SavedPaymentMethodId,
            Amount = chargeAmount,
            Description = "Post-purchase upsell",
            IdempotencyKey = idempotencyKey,
            IsServerKey = true,
            AllowAlreadyPaidInvoice = true
        }, ct);

        // Accepted but not settled, or no clear answer: the money may still be taken, so this is not a failure.
        if (chargeResult.ResultObject is { Success: true, Status: PaymentResultStatus.Pending }
            or { Success: false, IsTransientFailure: true })
        {
            // A repeat of a charge that already completed is replayed without its status.
            var normalizedKey = PaymentIdempotencyKeyHelper.Normalize(idempotencyKey);
            if (invoice.Payments?.Any(p => p.PaymentSuccess && p.IdempotencyKey == normalizedKey) == true)
            {
                return OperationResult<PostPurchaseResultDto>.Fail(
                    "This item has already been paid for. Please contact support if it is missing from your order.");
            }

            var pendingTransactionId = string.IsNullOrWhiteSpace(chargeResult.ResultObject.TransactionId)
                ? null
                : chargeResult.ResultObject.TransactionId.Trim();
            var isPending = await SavePendingChargeAsync(invoice, new PostPurchasePendingCharge
            {
                ProviderAlias = savedMethod.ProviderAlias,
                TransactionId = pendingTransactionId,
                Amount = chargeAmount,
                StartedUtc = chargeStartedUtc,
                InvoiceTotal = invoice.Total,
                UpsellRuleId = parameters.UpsellRuleId,
                ProductId = parameters.ProductId,
                Quantity = parameters.Quantity,
                Addons = parameters.Addons?.ToList() ?? []
            });

            return isPending
                ? PendingChargeResult(pendingTransactionId)
                : OperationResult<PostPurchaseResultDto>.Fail("Payment failed.");
        }

        if (!chargeResult.Success || chargeResult.ResultObject == null)
        {
            var errorMsg = chargeResult.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Error)
                .Select(m => m.Message)
                .FirstOrDefault() ?? "Payment failed.";
            return OperationResult<PostPurchaseResultDto>.Fail(errorMsg);
        }

        var paymentResult = chargeResult.ResultObject;
        if (!paymentResult.Success ||
            paymentResult.Status is not (PaymentResultStatus.Completed or PaymentResultStatus.Authorized))
        {
            var statusError = paymentResult.ErrorMessage ??
                (paymentResult.Status == PaymentResultStatus.RequiresAction
                    ? "Payment requires additional verification and could not be completed automatically."
                    : "Payment could not be completed.");
            return OperationResult<PostPurchaseResultDto>.Fail(statusError);
        }

        // From this point on the customer has been charged: never allow client disconnect/cancellation to abort persistence
        var postChargeCt = CancellationToken.None;

        var transactionId = string.IsNullOrWhiteSpace(paymentResult.TransactionId)
            ? BuildDeterministicTransactionId(idempotencyKey)
            : paymentResult.TransactionId.Trim();
        var recordedChargeAmount = paymentResult.Amount.HasValue && paymentResult.Amount.Value > 0m
            ? currencyService.Round(paymentResult.Amount.Value, invoice.CurrencyCode)
            : chargeAmount;
        var hasSettlementData = !string.IsNullOrWhiteSpace(paymentResult.SettlementCurrency) ||
                                paymentResult.SettlementExchangeRate.HasValue ||
                                paymentResult.SettlementAmount.HasValue;

        var takenPayment = $"A post-purchase payment of {currencyService.FormatAmount(recordedChargeAmount, invoice.CurrencyCode)} " +
                           $"via {savedMethod.ProviderAlias} ({transactionId}) was taken, but";
        var notSavedNote = $"{takenPayment} it could not be saved, so the extra item was not added and the order stays on hold. " +
                           "Check the payment with the payment provider. Then add the payment and the item, or refund it.";

        // Record the payment durably first so captured charges are never lost on edit failure,
        // deferring PaymentCreatedNotification until EditInvoiceAsync persists the upsell lines
        // and updated totals so downstream listeners never observe pre-edit Overpaid invoices.
        CrudResult<Payment> recordResult;
        try
        {
            recordResult = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = parameters.InvoiceId,
                ProviderAlias = savedMethod.ProviderAlias,
                MethodDisplayName = savedMethod.DisplayLabel,
                TransactionId = transactionId,
                IdempotencyKey = idempotencyKey,
                Amount = recordedChargeAmount,
                CurrencyCode = invoice.CurrencyCode,
                Description = "Post-purchase upsell",
                CaptureStatus = paymentResult.Status == PaymentResultStatus.Authorized
                    ? PaymentCaptureStatus.Authorized
                    : PaymentCaptureStatus.Captured,
                SettlementCurrencyCode = paymentResult.SettlementCurrency,
                SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                SettlementAmount = paymentResult.SettlementAmount,
                SettlementExchangeRateSource = hasSettlementData ? savedMethod.ProviderAlias : null,
                RiskScore = paymentResult.RiskScore,
                RiskScoreSource = paymentResult.RiskScoreSource,
                DeferCreatedNotification = true
            }, postChargeCt);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "Exception recording captured post-purchase payment. InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}. Manual review required.",
                parameters.InvoiceId,
                recordedChargeAmount,
                transactionId);

            await TryFlagForManualReviewAsync(parameters.InvoiceId, notSavedNote);
            return OperationResult<PostPurchaseResultDto>.Fail(
                "Payment captured but failed to record. Please contact support.");
        }

        if (!recordResult.Success || recordResult.ResultObject == null)
        {
            logger.LogCritical(
                "Post-purchase payment captured but failed to record. InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}. Manual review required.",
                parameters.InvoiceId,
                recordedChargeAmount,
                transactionId);

            await TryFlagForManualReviewAsync(parameters.InvoiceId, notSavedNote);

            return OperationResult<PostPurchaseResultDto>.Fail(
                "Payment captured but failed to record. Please contact support.");
        }

        var isDuplicatePaymentReplay = recordResult.Messages.Any(m =>
            m.ResultMessageType == ResultMessageType.Warning &&
            m.Message?.Contains("already recorded", StringComparison.OrdinalIgnoreCase) == true);
        var preEditOrderIds = (invoice.Orders ?? []).Select(o => o.Id).ToHashSet();

        if (isDuplicatePaymentReplay)
        {
            // An earlier request took this payment. The item is there when its line is newer than the payment.
            var paidAt = recordResult.ResultObject.DateCreated;
            var current = await invoiceService.GetInvoiceAsync(parameters.InvoiceId, postChargeCt) ?? invoice;
            if ((current.Orders ?? []).SelectMany(o => o.LineItems ?? []).Any(l => l.ProductId == parameters.ProductId && l.DateCreated >= paidAt))
            {
                await CompleteAddedItemAsync(
                    current,
                    current.Orders!.Where(o => o.DateCreated < paidAt).Select(o => o.Id).ToHashSet(),
                    parameters.UpsellRuleId,
                    parameters.ProductId,
                    analyticsPresentmentAmount: null);
                return OperationResult<PostPurchaseResultDto>.Ok(BuildAddedResult());
            }
        }

        // Apply invoice changes
        OperationResult<EditInvoiceResultDto> editResult;
        try
        {
            editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = parameters.InvoiceId,
                Request = editRequest,
                AuthorId = invoice.CustomerId,
                AuthorName = "PostPurchase",
                // Tax or prices can have changed during the charge. Never leave the order overpaid or underpaid.
                ExpectedTotal = invoice.Total + recordedChargeAmount,
            }, postChargeCt);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "Exception applying invoice edit after successful post-purchase charge. InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}. Order remains OnHold for manual review.",
                parameters.InvoiceId,
                recordedChargeAmount,
                transactionId);

            await TryFlagForManualReviewAsync(
                parameters.InvoiceId,
                $"{takenPayment} updating the order failed, so it stays on hold. Add the extra item if it is missing, or refund the payment.");
            if (!isDuplicatePaymentReplay)
            {
                await paymentService.PublishPaymentCreatedNotificationAsync(recordResult.ResultObject, postChargeCt);
            }

            return OperationResult<PostPurchaseResultDto>.Fail(
                "Payment captured but order update failed. Please contact support.");
        }

        if (!editResult.Success)
        {
            logger.LogCritical(
                "Invoice edit failed after successful payment charge. InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}. Order remains OnHold for manual review.",
                parameters.InvoiceId, recordedChargeAmount, transactionId);

            await TryFlagForManualReviewAsync(
                parameters.InvoiceId,
                $"{takenPayment} the extra item was not added and the order stays on hold: {editResult.ErrorMessage ?? "The order could not be updated."} " +
                "Add the item or refund the payment.");
            if (!isDuplicatePaymentReplay)
            {
                await paymentService.PublishPaymentCreatedNotificationAsync(recordResult.ResultObject, postChargeCt);
            }

            return OperationResult<PostPurchaseResultDto>.Fail(
                "Payment captured but order update failed. Please contact support.");
        }

        // Now that upsell line items and totals are durably persisted, publish the deferred PaymentCreatedNotification
        // so emails, webhooks, audit trail, and Automate observe the complete post-upsell invoice.
        if (!isDuplicatePaymentReplay)
        {
            await paymentService.PublishPaymentCreatedNotificationAsync(recordResult.ResultObject, postChargeCt);
        }

        await CompleteAddedItemAsync(
            invoice,
            preEditOrderIds,
            parameters.UpsellRuleId,
            parameters.ProductId,
            subTotalDelta - discountDelta > 0m ? subTotalDelta - discountDelta : recordedChargeAmount);

        return OperationResult<PostPurchaseResultDto>.Ok(BuildAddedResult());

        PostPurchaseResultDto BuildAddedResult() => new()
        {
            Success = true,
            PaymentTransactionId = transactionId,
            AmountCharged = recordedChargeAmount,
            FormattedAmountCharged = FormatAsInOffer(recordedChargeAmount, invoice.CurrencyCode),
        };
    }

    /// <summary>
    /// Finishes an item that is paid for and already on the invoice: digital links, new orders, hold release, analytics.
    /// Without an amount the sale is not counted, because an earlier request did that.
    /// </summary>
    private async Task CompleteAddedItemAsync(
        Invoice invoice,
        HashSet<Guid> preEditOrderIds,
        Guid upsellRuleId,
        Guid productId,
        decimal? analyticsPresentmentAmount)
    {
        // The customer has paid: never let a disconnect stop this half-way.
        var ct = CancellationToken.None;

        // Reload fresh invoice after edit so new cross-warehouse orders and digital items are handled accurately
        var updatedInvoice = await invoiceService.GetInvoiceAsync(invoice.Id, ct) ?? invoice;

        await HandlePostEditDigitalAndNewOrdersAsync(updatedInvoice, preEditOrderIds, ct);

        // Reload once more before releasing holds if new orders were processed
        var releaseInvoice = await invoiceService.GetInvoiceAsync(invoice.Id, ct) ?? updatedInvoice;
        var release = await ReleaseHoldAsync(releaseInvoice, ct);
        if (release.Completed)
        {
            await ClearPostPurchaseMetadataAsync(releaseInvoice.Id, ct);
        }

        if (analyticsPresentmentAmount is not { } conversionAmount)
        {
            return;
        }

        // Record conversion analytics (net product revenue in store currency; never fail the already-captured purchase)
        try
        {
            var effectiveSettings = await GetEffectiveStoreSettingsAsync(ct);

            await analyticsService.RecordConversionAsync(new RecordUpsellConversionParameters
            {
                UpsellRuleId = upsellRuleId,
                ProductId = productId,
                CustomerId = invoice.CustomerId,
                InvoiceId = invoice.Id,
                Amount = ConvertPresentmentToStoreCurrency(invoice, conversionAmount, effectiveSettings.StoreCurrencyCode),
                DisplayLocation = UpsellDisplayLocation.Confirmation,
            }, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to record post-purchase conversion analytics for invoice {InvoiceId}, rule {UpsellRuleId}.",
                invoice.Id,
                upsellRuleId);
        }
    }

    // Success stays false because the item is not on the order yet, so existing clients never report it as added.
    private static OperationResult<PostPurchaseResultDto> PendingChargeResult(string? transactionId) =>
        OperationResult<PostPurchaseResultDto>.Ok(new PostPurchaseResultDto
        {
            Success = false,
            IsPending = true,
            ErrorMessage = PendingChargeMessage,
            PaymentTransactionId = transactionId,
        });

    /// <summary>
    /// Saves a charge that has not settled. Returns false when the gateway has already reported that it failed.
    /// </summary>
    private async Task<bool> SavePendingChargeAsync(Invoice invoice, PostPurchasePendingCharge charge)
    {
        var payment = $"{currencyService.FormatAmount(charge.Amount, invoice.CurrencyCode)} via {charge.ProviderAlias} " +
                      $"({charge.TransactionId ?? "no transaction ID"})";
        var hasFailed = false;
        var hasUnclearFailure = false;
        try
        {
            await UpdateInvoiceExtendedDataAsync(
                invoice.Id,
                data =>
                {
                    hasFailed = PostPurchaseInvoiceState.HasEarlyFailure(data, charge);
                    if (hasFailed)
                    {
                        data.Remove(PostPurchaseInvoiceState.EarlyFailuresKey);
                        return;
                    }

                    hasUnclearFailure = PostPurchaseInvoiceState.HasUnclearEarlyFailure(data, charge);
                    PostPurchaseInvoiceState.WritePendingCharge(data, charge);
                    data.Remove(PostPurchaseEligibleKey);
                    data.Remove(PostPurchasePendingVaultProviderKey);
                },
                CancellationToken.None,
                () => hasFailed
                    ? $"A post-purchase payment of {payment} failed. The extra item was not added."
                    : $"A post-purchase payment of {payment} has not been confirmed yet. The order stays on hold. The extra item is " +
                      "added when the payment settles. If the payment never arrives, use Release hold on the order." +
                      (hasUnclearFailure
                          ? $" {charge.ProviderAlias} also reported a failed payment that may be this one or an earlier attempt: check it with the payment provider."
                          : string.Empty));
        }
        catch (Exception ex)
        {
            // Without the record a retry could charge again, so close the window.
            logger.LogCritical(
                ex,
                "Failed to save the pending post-purchase charge on invoice {InvoiceId}. Amount={Amount}, TransactionId={TransactionId}. Manual review required.",
                invoice.Id,
                charge.Amount,
                charge.TransactionId);
            await TryFlagForManualReviewAsync(
                invoice.Id,
                $"A post-purchase payment of {payment} was started, but its result could not be saved. The extra item was not added and the " +
                "order stays on hold. Check the payment with the payment provider. Then add the item or refund the payment.");
        }

        return !hasFailed;
    }

    /// <summary>
    /// Adds the item of a pending charge once its payment is on the invoice, then releases the order. If the item can
    /// no longer be added for exactly the amount paid, or the order was changed meanwhile, staff get a note and a held
    /// order stays on hold. Call under the invoice lock.
    /// </summary>
    private async Task TrySettlePendingChargeAsync(Invoice invoice)
    {
        var charge = PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData);
        if (charge == null || invoice.Payments?.FirstOrDefault(p => IsPaymentForCharge(p, charge)) is not { } payment)
            return;

        // The payment has been taken: never let a disconnect stop this half-way.
        var ct = CancellationToken.None;

        // Staff may have added the item by hand, so a changed order is never edited here.
        var isOrderChanged = charge.IsOrderChanged || invoice.Total != charge.InvoiceTotal;
        if (isOrderChanged && charge.TransactionId == null && IsPaymentForOrderChange(invoice, charge))
        {
            // Keep waiting for the charge, from here on: if it does settle, the shopper has paid twice.
            await UpdateInvoiceExtendedDataAsync(invoice.Id, data => PostPurchaseInvoiceState.WritePendingCharge(data, charge with
            {
                StartedUtc = invoice.Payments.Max(p => p.DateCreated),
                InvoiceTotal = invoice.Total,
                IsOrderChanged = true
            }), ct);
            return;
        }

        // Claim the charge before editing. If the process stops part-way the order is left for review, not edited twice.
        await UpdateInvoiceExtendedDataAsync(invoice.Id, data =>
        {
            data.Remove(PostPurchaseInvoiceState.PendingChargeKey);
            data[PostPurchaseInvoiceState.NeedsReviewKey] = true;
        }, ct);

        var preEditOrderIds = (invoice.Orders ?? []).Select(o => o.Id).ToHashSet();
        string? problem;
        var analyticsAmount = payment.Amount;
        try
        {
            (problem, analyticsAmount) = isOrderChanged
                ? ("The order was changed after the charge, so the item may already be on it.", payment.Amount)
                : await AddPaidItemAsync(invoice, charge, payment.Amount, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add the post-purchase item to invoice {InvoiceId} after its payment settled.", invoice.Id);
            problem = "The order could not be updated.";
        }

        if (problem != null)
        {
            logger.LogCritical(
                "Post-purchase payment settled but the item was not added. InvoiceId={InvoiceId}, Amount={Amount}, TransactionId={TransactionId}, Reason={Reason}. Manual review required.",
                invoice.Id,
                payment.Amount,
                payment.TransactionId,
                problem);
            await UpdateInvoiceExtendedDataAsync(
                invoice.Id,
                _ => { },
                ct,
                () => $"A post-purchase payment of {currencyService.FormatAmount(payment.Amount, invoice.CurrencyCode)} settled, but the extra item could not be added: {problem} " +
                (isOrderChanged
                    ? "Add the item if it is missing, or refund the payment if the order is overpaid."
                    : "Add the item or refund the payment."));
            return;
        }

        await UpdateInvoiceExtendedDataAsync(invoice.Id, data => data.Remove(PostPurchaseInvoiceState.NeedsReviewKey), ct);
        await CompleteAddedItemAsync(invoice, preEditOrderIds, charge.UpsellRuleId, charge.ProductId, analyticsAmount);
    }

    private async Task<(string? Problem, decimal AnalyticsAmount)> AddPaidItemAsync(
        Invoice invoice,
        PostPurchasePendingCharge charge,
        decimal paidAmount,
        CancellationToken ct)
    {
        var (canEdit, cannotEditReason) = CanEditInvoiceForPostPurchase(invoice);
        if (!canEdit)
            return (cannotEditReason ?? "This order can no longer be modified.", paidAmount);

        if (invoice.Orders?.Any(o => !string.IsNullOrWhiteSpace(o.FulfilmentProviderReference)) == true)
            return ("The order has already been sent to the fulfilment provider.", paidAmount);

        var (editRequest, _, unavailableReason) = await BuildEditRequestAsync(
            invoice,
            charge.ProductId,
            charge.Quantity,
            charge.Addons,
            ct);
        if (editRequest == null)
            return (unavailableReason ?? "Product is unavailable.", paidAmount);

        var preview = await invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, editRequest, ct);
        if (preview == null)
            return ("Unable to preview order changes.", paidAmount);

        if (GetBlockingPreviewWarning(preview) is { } blockingWarning)
            return (blockingWarning == TaxUnknownMessage ? "Its tax is not known, because the tax provider does not answer." : blockingWarning, paidAmount);

        // The price may have changed since the charge. Never leave the order overpaid or underpaid.
        var itemTotal = currencyService.Round(preview.Total - invoice.Total, invoice.CurrencyCode);
        if (itemTotal != paidAmount)
        {
            return ($"It now costs {currencyService.FormatAmount(itemTotal, invoice.CurrencyCode)}.", paidAmount);
        }

        var editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = editRequest,
            AuthorId = invoice.CustomerId,
            AuthorName = "PostPurchase",
            ExpectedTotal = invoice.Total + paidAmount,
        }, ct);
        if (!editResult.Success)
            return (editResult.ErrorMessage ?? "The order could not be updated.", paidAmount);

        var netProduct = currencyService.Round(
            preview.SubTotal - invoice.SubTotal - Math.Max(0m, preview.DiscountTotal - Math.Max(0m, invoice.Discount)),
            invoice.CurrencyCode);
        return (null, netProduct > 0m ? netProduct : paidAmount);
    }

    private static bool IsPaymentForCharge(Payment payment, PostPurchasePendingCharge charge)
    {
        if (!payment.PaymentSuccess ||
            payment.PaymentType != PaymentType.Payment ||
            !string.Equals(payment.PaymentProviderAlias, charge.ProviderAlias, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // The gateway never answered, so only its later report of the same amount can identify the payment.
        return charge.TransactionId == null
            ? payment.Amount == charge.Amount && payment.DateCreated > charge.StartedUtc
            : string.Equals(payment.TransactionId, charge.TransactionId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the money since the charge is exactly what the order changed by, so it belongs to that change. A refund
    /// can be part of the change (an item was taken off) or not (goodwill), so both ways of counting are tried. An
    /// overpaid order has one payment too many, which must be the charge.
    /// </summary>
    private bool IsPaymentForOrderChange(Invoice invoice, PostPurchasePendingCharge charge)
    {
        var later = (invoice.Payments ?? []).Where(p => p.PaymentSuccess && p.DateCreated > charge.StartedUtc).ToList();
        var paid = later.Where(p => p.PaymentType == PaymentType.Payment).Sum(p => p.Amount);
        var returned = later.Where(p => p.PaymentType != PaymentType.Payment).Sum(p => Math.Abs(p.Amount));
        var change = invoice.Total - charge.InvoiceTotal;
        if (change != paid && change != paid - returned)
            return false;

        return paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        }).CreditDue == 0m;
    }

    public async Task<OperationResult<bool>> SkipUpsellsAsync(
        Guid invoiceId,
        CancellationToken ct = default)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, ct);

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
            return OperationResult<bool>.Fail("Invoice not found.");

        if (IsFlaggedForManualReview(invoice))
            return OperationResult<bool>.Fail("This order is flagged for manual review and cannot be released automatically.");

        if (PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) != null)
            return OperationResult<bool>.Fail(PendingChargeMessage);

        var release = await ReleaseHoldAsync(invoice, ct);
        if (!release.Completed)
            return OperationResult<bool>.Fail("Unable to release fulfillment hold for one or more orders.");

        await ClearPostPurchaseMetadataAsync(invoiceId, ct);

        return OperationResult<bool>.Ok(true);
    }

    public async Task<bool> IsPostPurchaseWindowValidAsync(
        Guid invoiceId,
        CancellationToken ct = default)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
            return false;

        if (!invoice.ExtendedData.TryGetValue(PostPurchaseEligibleKey, out var eligible) ||
            !Convert.ToBoolean(eligible.UnwrapJsonElement()))
        {
            return false;
        }

        return TryGetPostPurchaseWindowEnd(invoice, out var endsAt) &&
               DateTime.UtcNow < endsAt &&
               !await IsHeldBySomeoneElseAsync(invoice, ct);
    }

    public async Task<int> ReleaseExpiredHoldsAsync(CancellationToken ct = default)
    {
        List<Invoice> onHoldInvoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            onHoldInvoices = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Orders)
                    .Where(i => !i.IsDeleted &&
                                !i.IsCancelled &&
                                i.Orders!.Any(o => o.Status == OrderStatus.OnHold))
                    .ToListAsync(ct));
            scope.Complete();
        }

        if (onHoldInvoices.Count == 0)
            return 0;

        var now = DateTime.UtcNow;
        var expiredInvoiceIds = new List<Guid>();

        foreach (var candidate in onHoldInvoices)
        {
            if (IsFlaggedForManualReview(candidate))
                continue;

            if (!HasPostPurchaseWindowMetadata(candidate))
                continue;

            // A pending charge does not wait for the window: its payment may already be here.
            if (PostPurchaseInvoiceState.ReadPendingCharge(candidate.ExtendedData) != null)
            {
                expiredInvoiceIds.Add(candidate.Id);
                continue;
            }

            if (!TryGetPostPurchaseWindowEnd(candidate, out var endsAt) || endsAt <= now)
            {
                expiredInvoiceIds.Add(candidate.Id);
            }
        }

        var releasedCount = 0;
        foreach (var invoiceId in expiredInvoiceIds)
        {
            ct.ThrowIfCancellationRequested();

            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, ct);

            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
                continue;

            if (IsFlaggedForManualReview(invoice) || !HasPostPurchaseWindowMetadata(invoice))
                continue;

            if (PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) != null)
            {
                await TrySettlePendingChargeAsync(invoice);
                continue;
            }

            if (TryGetPostPurchaseWindowEnd(invoice, out var endsAt) && endsAt > DateTime.UtcNow)
                continue;

            var release = await ReleaseHoldAsync(invoice, ct);
            if (release.ReleasedAny)
            {
                releasedCount++;
            }

            if (release.Completed)
            {
                await ClearPostPurchaseMetadataAsync(invoice.Id, ct);
            }
        }

        return releasedCount;
    }

    // =====================================================
    // Helpers
    // =====================================================

    /// <summary>
    /// Returns the orders this window put on hold to the status they had before. Orders held for any other reason are
    /// left alone, and so is everything while money may have been taken for an item that is not on the order.
    /// Completed means the window has nothing left to release, so its metadata can go.
    /// </summary>
    private async Task<(bool Completed, bool ReleasedAny)> ReleaseHoldAsync(
        Invoice invoice,
        CancellationToken ct,
        string reason = "Post-purchase window ended")
    {
        if (IsFlaggedForManualReview(invoice) ||
            PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) != null)
        {
            return (false, false);
        }

        var completed = true;
        var releasedAny = false;

        foreach (var (orderId, originalStatus) in PostPurchaseInvoiceState.ReadHeldOrders(invoice.ExtendedData))
        {
            if (!await CanReleaseOrderAsync(orderId, ct))
                continue;

            var statusResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = orderId,
                NewStatus = originalStatus,
                ExpectedCurrentStatus = OrderStatus.OnHold,
                InternalReason = reason,
                RequestedBy = OrderHoldOwner.PostPurchase,
            }, ct);

            if (statusResult.Success && statusResult.ResultObject)
            {
                releasedAny = true;
                continue;
            }

            // Someone else took over the order while it was being released: it is no longer ours to release.
            if (!await CanReleaseOrderAsync(orderId, ct))
                continue;

            completed = false;
            logger.LogWarning(
                "Failed to release post-purchase hold for order {OrderId} (invoice {InvoiceId}): {Error}",
                orderId,
                invoice.Id,
                statusResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");
        }

        return (completed, releasedAny);
    }

    /// <summary>
    /// Whether an order is on hold for a reason other than this window: staff, a late payment, a dispute or the
    /// fulfilment provider. Nothing is offered then, because nobody knows yet whether the order goes ahead.
    /// </summary>
    private async Task<bool> IsHeldBySomeoneElseAsync(Invoice invoice, CancellationToken ct)
    {
        foreach (var order in (invoice.Orders ?? []).Where(o => o.Status == OrderStatus.OnHold))
        {
            if (!await CanReleaseOrderAsync(order.Id, ct))
                return true;
        }

        return false;
    }

    private async Task<bool> CanReleaseOrderAsync(Guid orderId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var canRelease = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .AsNoTracking()
                .Include(o => o.Invoice)
                .FirstOrDefaultAsync(o => o.Id == orderId, ct) is { } order &&
            await OrderHoldState.CanReleaseAsync(db, order, OrderHoldOwner.PostPurchase, ct));
        scope.Complete();
        return canRelease;
    }

    private async Task ReleaseHoldIfEligibleUnderLockAsync(Guid invoiceId, CancellationToken ct)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, ct);
        var latestInvoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (latestInvoice == null)
        {
            return;
        }

        var release = await ReleaseHoldAsync(latestInvoice, ct);
        if (release.Completed)
        {
            await ClearPostPurchaseMetadataAsync(latestInvoice.Id, ct);
        }
    }

    private async Task TryFlagForManualReviewAsync(Guid invoiceId, string staffNote)
    {
        try
        {
            await UpdateInvoiceExtendedDataAsync(invoiceId, data =>
            {
                data.Remove(PostPurchaseEligibleKey);
                data.Remove(PostPurchaseWindowEndsKey);
                data.Remove(PostPurchasePendingVaultProviderKey);
                data[PostPurchaseInvoiceState.NeedsReviewKey] = true;
            }, CancellationToken.None, () => staffNote);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "Failed to persist PostPurchaseNeedsReview flag on invoice {InvoiceId}. Manual intervention required.",
                invoiceId);
        }
    }

    private async Task HandlePostEditDigitalAndNewOrdersAsync(
        Invoice updatedInvoice,
        HashSet<Guid> preEditOrderIds,
        CancellationToken ct)
    {
        // 1. Create download links & send digital delivery notifications for any newly added digital products
        if (digitalProductService != null)
        {
            try
            {
                var linksResult = await digitalProductService.CreateDownloadLinksWithStatusAsync(
                    new CreateDownloadLinksParameters { InvoiceId = updatedInvoice.Id },
                    ct);

                if (linksResult.Success &&
                    linksResult.ResultObject is { CreatedNewLinks: true, Links.Count: > 0 } linkStatus &&
                    notificationPublisher != null)
                {
                    await notificationPublisher.PublishAsync(
                        new DigitalProductDeliveredNotification(updatedInvoice, linkStatus.Links),
                        ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to create/deliver digital download links after post-purchase edit on invoice {InvoiceId}.",
                    updatedInvoice.Id);
            }
        }

        // 2. Transition any newly created cross-warehouse orders out of Pending
        var newOrders = (updatedInvoice.Orders ?? [])
            .Where(o => !preEditOrderIds.Contains(o.Id) && o.Status == OrderStatus.Pending)
            .ToList();

        foreach (var newOrder in newOrders)
        {
            try
            {
                var productItems = (newOrder.LineItems ?? [])
                    .Where(li => li.LineItemType == LineItemType.Product)
                    .ToList();

                var isDigitalOnlyOrder = productItems.Count > 0 && productItems.All(IsDigitalOrderLineItem);

                if (isDigitalOnlyOrder)
                {
                    await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
                    {
                        OrderId = newOrder.Id,
                        NewStatus = OrderStatus.Completed,
                        InternalReason = "Digital post-purchase upsell order auto-completed"
                    }, ct);
                    continue;
                }

                var readyResult = await invoiceService.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
                {
                    OrderId = newOrder.Id,
                    NewStatus = OrderStatus.ReadyToFulfill,
                    InternalReason = "Post-purchase upsell order ready for fulfillment"
                }, ct);

                if (readyResult.Success &&
                    fulfilmentSubmissionService != null &&
                    string.IsNullOrWhiteSpace(newOrder.FulfilmentProviderReference))
                {
                    await fulfilmentSubmissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
                    {
                        OrderId = newOrder.Id,
                        Source = FulfilmentSubmissionSource.PaymentCreated,
                        RequirePaidInvoice = true
                    }, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to advance/submit newly created post-purchase order {OrderId} on invoice {InvoiceId}.",
                    newOrder.Id,
                    updatedInvoice.Id);
            }
        }
    }

    private static bool IsDigitalOrderLineItem(LineItem li)
    {
        if (!li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var val))
        {
            return false;
        }

        var unwrapped = val.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private (bool CanEdit, string? Reason) CanEditInvoiceForPostPurchase(Invoice invoice)
    {
        if (invoice.IsDeleted || invoice.IsCancelled)
        {
            return (false, "Cannot modify a cancelled or deleted order.");
        }

        if (!HasValidMultiCurrencyExchangeRate(invoice))
        {
            return (false, "Cannot modify a multi-currency order without a locked exchange rate.");
        }

        var orders = invoice.Orders?.ToList() ?? [];
        if (orders.Any(o => o.Status == OrderStatus.Cancelled))
        {
            return (false, "Cannot modify a cancelled order.");
        }

        if (orders.Any(o => o.Status is OrderStatus.Shipped or OrderStatus.PartiallyShipped or OrderStatus.Completed))
        {
            return (false, "Cannot modify an order that has already been shipped or completed.");
        }

        if (orders.Any(o =>
                o.Status == OrderStatus.Processing &&
                o.Shipments?.Any(s => s.Status != ShipmentStatus.Cancelled) == true))
        {
            return (false, "Cannot modify an order while shipments are in preparation.");
        }

        return (true, null);
    }

    private static string? GetBlockingPreviewWarning(PreviewEditResultDto preview)
    {
        foreach (var warning in preview.Warnings ?? [])
        {
            if (string.IsNullOrWhiteSpace(warning)) continue;
            if (warning.Contains("required add-on", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("invalid for this product", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("does not support add-ons", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("stock", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("cannot edit", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("tax calculation", StringComparison.OrdinalIgnoreCase))
            {
                return warning;
            }
        }

        return preview.IsTaxEstimated ? TaxUnknownMessage : null;
    }

    private async Task<List<UpsellSuggestion>> FilterEligiblePostPurchaseSuggestionsAsync(
        List<UpsellSuggestion> suggestions,
        CancellationToken ct)
    {
        if (suggestions.Count == 0)
        {
            return [];
        }

        var rootIds = suggestions
            .SelectMany(s => s.Products)
            .Select(p => p.ProductRootId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        var rootsWithRequiredAddons = new HashSet<Guid>();
        if (rootIds.Count > 0)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var roots = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Where(r => rootIds.Contains(r.Id))
                    .Select(r => new { r.Id, r.ProductOptions })
                    .ToListAsync(ct));
            scope.Complete();

            foreach (var root in roots)
            {
                if (root.ProductOptions.Any(o => !o.IsVariant && o.IsRequired))
                {
                    rootsWithRequiredAddons.Add(root.Id);
                }
            }
        }

        var filtered = new List<UpsellSuggestion>();
        foreach (var suggestion in suggestions)
        {
            var eligibleProducts = suggestion.Products
                .Where(p => !rootsWithRequiredAddons.Contains(p.ProductRootId))
                .ToList();

            if (eligibleProducts.Count > 0)
            {
                filtered.Add(new UpsellSuggestion
                {
                    UpsellRuleId = suggestion.UpsellRuleId,
                    Heading = suggestion.Heading,
                    Message = suggestion.Message,
                    CheckoutMode = suggestion.CheckoutMode,
                    DefaultChecked = suggestion.DefaultChecked,
                    AutoAddToBasket = suggestion.AutoAddToBasket,
                    DisplayStyles = suggestion.DisplayStyles,
                    Products = eligibleProducts
                });
            }
        }

        return filtered;
    }

    private async Task<decimal> EstimateShippingTaxDeltaAsync(
        Invoice invoice,
        decimal shippingDelta,
        decimal totalTaxDelta,
        bool shippingPricesIncludeTax,
        CancellationToken ct)
    {
        if (shippingDelta <= 0m || totalTaxDelta <= 0m)
        {
            return 0m;
        }

        var countryCode = invoice.ShippingAddress?.CountryCode ?? invoice.BillingAddress?.CountryCode;
        var regionCode = invoice.ShippingAddress?.CountyState?.RegionCode ?? invoice.BillingAddress?.CountyState?.RegionCode;

        if (taxProviderManager != null && !string.IsNullOrWhiteSpace(countryCode))
        {
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var shippingTaxConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(countryCode, regionCode, ct);
            if (shippingTaxConfig.Mode == ShippingTaxMode.NotTaxed)
            {
                return 0m;
            }

            if (shippingTaxConfig.Mode == ShippingTaxMode.FixedRate && shippingTaxConfig.Rate is > 0m)
            {
                var fixedTax = shippingPricesIncludeTax
                    ? Math.Max(0m, shippingDelta - currencyService.Round(shippingDelta / (1m + (shippingTaxConfig.Rate.Value / 100m)), invoice.CurrencyCode))
                    : currencyService.Round(shippingDelta * (shippingTaxConfig.Rate.Value / 100m), invoice.CurrencyCode);
                return Math.Min(totalTaxDelta, fixedTax);
            }

            if (shippingTaxConfig.Mode == ShippingTaxMode.Proportional)
            {
                var items = (invoice.Orders ?? [])
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                    .ToList();
                var totalBase = items.Sum(li => li.Amount * li.Quantity);
                if (totalBase > 0m)
                {
                    var weightedRate = items
                        .Where(li => li.IsTaxable && li.TaxRate > 0m)
                        .Sum(li => li.Amount * li.Quantity * li.TaxRate / 100m) / totalBase;
                    var propTax = shippingPricesIncludeTax && weightedRate > 0m
                        ? Math.Max(0m, shippingDelta - currencyService.Round(shippingDelta / (1m + weightedRate), invoice.CurrencyCode))
                        : currencyService.Round(shippingDelta * weightedRate, invoice.CurrencyCode);
                    return Math.Min(totalTaxDelta, propTax);
                }
            }
        }

        return 0m;
    }

    private static string BuildDeterministicTransactionId(string idempotencyKey)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey));
        return "pp_" + Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
    }

    private static bool IsUsableSavedMethodForProvider(SavedPaymentMethod? method, Guid customerId, string providerAlias) =>
        method != null &&
        method.CustomerId == customerId &&
        string.Equals(method.ProviderAlias, providerAlias, StringComparison.OrdinalIgnoreCase) &&
        !IsExpired(method.ExpiryMonth, method.ExpiryYear);

    private static bool IsPostPurchaseEligibleFlagSet(Invoice invoice) =>
        invoice.ExtendedData.TryGetValue(PostPurchaseEligibleKey, out var flag) &&
        flag != null &&
        Convert.ToBoolean(flag.UnwrapJsonElement(), CultureInfo.InvariantCulture);

    private static bool IsPendingVaultForProvider(Invoice invoice, string providerAlias) =>
        invoice.ExtendedData.TryGetValue(PostPurchasePendingVaultProviderKey, out var pendingObj) &&
        string.Equals(pendingObj?.UnwrapJsonElement()?.ToString(), providerAlias, StringComparison.OrdinalIgnoreCase);

    private static string? SanitizeDescriptionToPlainText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var rawMarkup = trimmed;

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("markup", out var markupElement) &&
                    markupElement.ValueKind == JsonValueKind.String)
                {
                    rawMarkup = markupElement.GetString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
                // Not TipTap JSON
            }
        }

        var stripped = HtmlTagRegex.Replace(rawMarkup, " ");
        var decoded = WebUtility.HtmlDecode(stripped);
        var normalized = Regex.Replace(decoded, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private async Task UpdateInvoiceExtendedDataAsync(
        Guid invoiceId,
        Action<Dictionary<string, object>> mutate,
        CancellationToken ct,
        Func<string>? staffNote = null)
    {
        // Invoice edits and status changes rewrite the invoice under this lock, so take it to avoid lost updates.
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, ct);

                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
                if (invoice == null)
                    return false;

                mutate(invoice.ExtendedData);
                if (staffNote != null)
                {
                    invoice.Notes.Add(new InvoiceNote
                    {
                        DateCreated = DateTime.UtcNow,
                        Author = "System",
                        VisibleToCustomer = false,
                        Description = staffNote()
                    });
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, ct);
    }

    private async Task<UpsellContext?> BuildUpsellContextAsync(
        Invoice invoice,
        UpsellDisplayLocation location,
        CancellationToken ct)
    {
        var orderLineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue)
            .ToList() ?? [];

        if (orderLineItems.Count == 0)
        {
            return null;
        }

        var lineItems = await upsellContextBuilder.BuildLineItemsAsync(orderLineItems, ct);
        if (lineItems.Count == 0)
        {
            return null;
        }

        var effectiveSettings = await GetEffectiveStoreSettingsAsync(ct);
        var countryCode = invoice.ShippingAddress?.CountryCode
            ?? invoice.BillingAddress?.CountryCode
            ?? effectiveSettings.DefaultShippingCountry
            ?? "US";

        var regionCode = invoice.ShippingAddress?.CountyState?.RegionCode
            ?? invoice.BillingAddress?.CountyState?.RegionCode;

        return new UpsellContext
        {
            CustomerId = invoice.CustomerId,
            MarketId = invoice.MarketId,
            IsForPlacedOrder = true,
            LineItems = lineItems,
            CountryCode = countryCode,
            RegionCode = regionCode,
            Location = location,
            CheckoutModeFilter = CheckoutUpsellMode.PostPurchase,
            DisplayContext = await InvoiceOfferDisplayContext.CreateAsync(
                invoice, effectiveSettings, currencyService, storefrontContextService, ct)
        };
    }


    private async Task<(EditInvoiceDto? Request, Product? Product, string? UnavailableReason)> BuildEditRequestAsync(
        Invoice invoice,
        Guid productId,
        int quantity,
        List<OrderAddonDto>? addons,
        CancellationToken ct)
    {
        var (canEdit, cannotEditReason) = CanEditInvoiceForPostPurchase(invoice);
        if (!canEdit)
        {
            return (null, null, cannotEditReason ?? "This order can no longer be modified.");
        }

        if (quantity <= 0)
        {
            return (null, null, "Quantity must be at least 1.");
        }

        if (quantity > Constants.Basket.MaxLineItemQuantity)
        {
            return (null, null, $"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.");
        }

        if (string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
        {
            return (null, null, "Shipping address is missing.");
        }

        Product? product;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            product = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                    .FirstOrDefaultAsync(p => p.Id == productId, ct));
            scope.Complete();
        }

        if (product == null)
        {
            return (null, null, "Product not found.");
        }

        // Check for required add-ons that are not supplied in one-click post-purchase
        var requiredAddons = (product.ProductRoot?.ProductOptions ?? [])
            .Where(o => !o.IsVariant && o.IsRequired)
            .ToList();
        if (requiredAddons.Count > 0)
        {
            var suppliedOptionIds = (addons ?? []).Select(a => a.OptionId).ToHashSet();
            var missingRequired = requiredAddons
                .Where(o => !suppliedOptionIds.Contains(o.Id))
                .Select(o => string.IsNullOrWhiteSpace(o.Name) ? "Required option" : o.Name!.Trim())
                .ToList();
            if (missingRequired.Count > 0)
            {
                return (null, product, $"This product requires additional options ({string.Join(", ", missingRequired)}) and cannot be added in one click.");
            }
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScopeLease = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        var effectiveStoreId = await ResolveEffectiveInvoiceStoreIdAsync(invoice.StoreId, storeScopeTarget, ct);

        var fulfillment = await shippingService.GetFulfillmentOptionsForProductAsync(
            productId,
            invoice.ShippingAddress.CountryCode!,
            invoice.ShippingAddress.CountyState?.RegionCode,
            ct);

        if (!fulfillment.CanAddToOrder || fulfillment.FulfillingWarehouse == null)
        {
            return (null, product, fulfillment.BlockedReason ?? "Product is unavailable.");
        }

        var warehouseId = fulfillment.FulfillingWarehouse.Id;

        if (multiStoreService != null && effectiveStoreId.HasValue && effectiveStoreId.Value != Guid.Empty)
        {
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(effectiveStoreId.Value, ct);
            if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(warehouseId))
            {
                return (null, product, "Product is not available for fulfillment in this store.");
            }
        }

        var isTracked = await inventoryService.IsStockTrackedAsync(productId, warehouseId, ct);
        if (isTracked)
        {
            var available = await inventoryService.GetAvailableStockAsync(productId, warehouseId, ct);
            if (available < quantity)
            {
                return (null, product, (await GetEffectiveStoreSettingsAsync(ct)).ShowStockLevels
                    ? $"Only {available} left in stock."
                    : "There is not enough left in stock.");
            }
        }

        var selectionKey = ResolveSelectionKeyForWarehouse(invoice, warehouseId);

        var addProduct = new AddProductToOrderDto
        {
            ProductId = productId,
            Quantity = quantity,
            WarehouseId = warehouseId,
            Addons = addons ?? [],
            SelectionKey = selectionKey
        };

        if (!string.IsNullOrWhiteSpace(selectionKey) &&
            SelectionKeyExtensions.TryParse(selectionKey, out var shippingOptionId, out _, out _) &&
            shippingOptionId.HasValue)
        {
            addProduct.ShippingOptionId = shippingOptionId.Value;
        }

        var (shippingUpdates, error) = await CalculateShippingUpdatesAsync(invoice, addProduct, ct);
        if (error != null)
        {
            return (null, product, error);
        }

        var request = new EditInvoiceDto
        {
            ProductsToAdd = [addProduct],
            OrderShippingUpdates = shippingUpdates,
            EditReason = "Post-purchase upsell"
        };

        return (request, product, null);
    }

    private async Task<(List<OrderShippingUpdateDto> Updates, string? ErrorMessage)> CalculateShippingUpdatesAsync(
        Invoice invoice,
        AddProductToOrderDto productToAdd,
        CancellationToken ct)
    {
        var orders = invoice.Orders?.ToList() ?? [];
        if (orders.Count == 0)
        {
            return ([], null);
        }

        if (string.IsNullOrWhiteSpace(invoice.ShippingAddress?.CountryCode))
        {
            return ([], "Shipping address is missing.");
        }

        var orderLineItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue)
            .ToList();

        var productIds = orderLineItems
            .Select(li => li.ProductId!.Value)
            .Append(productToAdd.ProductId)
            .Distinct()
            .ToList();

        Dictionary<Guid, Product> products;
        Dictionary<Guid, Warehouses.Models.Warehouse> warehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (products, warehouses) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedProducts = productIds.Any()
                    ? await db.Products
                        .AsNoTracking()
                        .Include(p => p.ProductRoot!)
                            .ThenInclude(pr => pr!.ProductRootWarehouses.OrderBy(prw => prw.PriorityOrder))
                                .ThenInclude(prw => prw.Warehouse)

                        .Include(p => p.ProductRoot!)
                            .ThenInclude(pr => pr!.ProductRootWarehouses)
                                .ThenInclude(prw => prw.Warehouse)
                                    .ThenInclude(w => w!.ShippingOptions)

                        .Include(p => p.ProductWarehouses)
                            .ThenInclude(pw => pw.Warehouse)
                        .Include(p => p.ShippingOptions)
                        .Include(p => p.AllowedShippingOptions)
                        .Include(p => p.ExcludedShippingOptions)
                        .Where(p => productIds.Contains(p.Id))
                        .AsSplitQuery()
                        .ToDictionaryAsync(p => p.Id, ct)
                    : new Dictionary<Guid, Product>();

                var warehouseIds = loadedProducts.Values
                    .SelectMany(p => p.ProductRoot?.ProductRootWarehouses?.Select(prw => prw.WarehouseId) ?? [])
                    .Concat(loadedProducts.Values.SelectMany(p => p.ProductWarehouses?.Select(pw => pw.WarehouseId) ?? []))
                    .Concat(orders.Select(o => o.WarehouseId))
                    .Distinct()
                    .ToList();

                var loadedWarehouses = await db.Warehouses
                    .AsNoTracking()
                    .Include(w => w.ShippingOptions)
                    .Where(w => warehouseIds.Contains(w.Id))
                    .ToDictionaryAsync(w => w.Id, ct);

                return (loadedProducts, loadedWarehouses);
            });
            scope.Complete();
        }

        if (!products.TryGetValue(productToAdd.ProductId, out var newProduct))
        {
            return ([], "Product not found.");
        }

        List<LineItem> virtualLineItems = [];
        var lineItemShippingSelections = new Dictionary<Guid, (Guid WarehouseId, string SelectionKey)>();

        foreach (var order in orders)
        {
            var selectionKey = ResolveOrderSelectionKey(order);
            foreach (var lineItem in order.LineItems?.Where(li => li.ProductId.HasValue) ?? [])
            {
                if (!products.TryGetValue(lineItem.ProductId!.Value, out var product))
                {
                    continue;
                }

                var effectiveUnitPrice = lineItem.AmountInStoreCurrency ?? product.GetEffectiveSalePricing().EffectivePrice;
                var virtualLineItem = lineItemFactory.CreateForOrder(
                    lineItem,
                    lineItem.Quantity,
                    effectiveUnitPrice,
                    lineItem.CostInStoreCurrency ?? product.CostOfGoods);
                virtualLineItem.Id = lineItem.Id;
                virtualLineItems.Add(virtualLineItem);

                if (!string.IsNullOrWhiteSpace(selectionKey))
                {
                    lineItemShippingSelections[lineItem.Id] = (order.WarehouseId, selectionKey);
                }
            }
        }

        var newLineItem = lineItemFactory.CreateFromProduct(newProduct, productToAdd.Quantity);
        newLineItem.Name ??= newProduct.ProductRoot?.RootName ?? "Product";
        var newLineItemId = newLineItem.Id;
        virtualLineItems.Add(newLineItem);

        if (!string.IsNullOrWhiteSpace(productToAdd.SelectionKey) && productToAdd.WarehouseId != Guid.Empty)
        {
            lineItemShippingSelections[newLineItemId] = (productToAdd.WarehouseId, productToAdd.SelectionKey);
        }

        var effectiveSettings = await GetEffectiveStoreSettingsAsync(ct);
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveSettings.StoreCurrencyCode
            : invoice.StoreCurrencyCode;

        var currencySymbol = currencyService.GetCurrency(storeCurrency).Symbol;
        var virtualBasket = basketFactory.Create(invoice.CustomerId, storeCurrency, currencySymbol);
        virtualBasket.LineItems = virtualLineItems;
        virtualBasket.BillingAddress = invoice.BillingAddress;
        virtualBasket.ShippingAddress = invoice.ShippingAddress;

        var context = new OrderGroupingContext
        {
            Basket = virtualBasket,
            BillingAddress = invoice.BillingAddress,
            ShippingAddress = invoice.ShippingAddress,
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            Products = products,
            Warehouses = warehouses,
            LineItemShippingSelections = lineItemShippingSelections
        };

        var strategy = strategyResolver.GetStrategy();
        var groupingResult = await strategy.GroupItemsAsync(context, ct);
        if (!groupingResult.Success)
        {
            return ([], string.Join("; ", groupingResult.Errors));
        }

        var newItemGroup = groupingResult.Groups
            .FirstOrDefault(g => g.LineItems.Any(li => li.LineItemId == newLineItemId));
        if (newItemGroup != null && !string.IsNullOrWhiteSpace(newItemGroup.SelectedShippingOptionId))
        {
            productToAdd.SelectionKey = newItemGroup.SelectedShippingOptionId;
            if (SelectionKeyExtensions.TryParse(productToAdd.SelectionKey, out var optionId, out _, out _) &&
                optionId.HasValue)
            {
                productToAdd.ShippingOptionId = optionId.Value;
            }
        }

        var updates = new List<OrderShippingUpdateDto>();
        foreach (var group in groupingResult.Groups)
        {
            var matchingOrder = FindMatchingOrder(orders, group);
            if (matchingOrder == null)
            {
                continue;
            }

            var (newShippingCost, shippingError) = ResolveGroupShippingCost(group, invoice, matchingOrder, effectiveSettings.StoreCurrencyCode);
            if (shippingError != null)
            {
                return ([], shippingError);
            }

            if (newShippingCost != matchingOrder.ShippingCost)
            {
                updates.Add(new OrderShippingUpdateDto
                {
                    OrderId = matchingOrder.Id,
                    ShippingCost = newShippingCost
                });
            }
        }

        return (updates, null);
    }

    private static string? ResolveOrderSelectionKey(Order order)
    {
        if (order.ShippingOptionId != Guid.Empty)
        {
            return SelectionKeyExtensions.ForShippingOption(order.ShippingOptionId);
        }

        if (!string.IsNullOrWhiteSpace(order.ShippingProviderKey) &&
            !string.IsNullOrWhiteSpace(order.ShippingServiceCode))
        {
            return SelectionKeyExtensions.ForDynamicProvider(order.ShippingProviderKey, order.ShippingServiceCode);
        }

        return null;
    }

    private static string? ResolveSelectionKeyForWarehouse(Invoice invoice, Guid warehouseId)
    {
        var order = invoice.Orders?
            .FirstOrDefault(o => o.WarehouseId == warehouseId &&
                                 !string.IsNullOrWhiteSpace(ResolveOrderSelectionKey(o)));

        return order == null ? null : ResolveOrderSelectionKey(order);
    }

    private static Order? FindMatchingOrder(IReadOnlyCollection<Order> orders, OrderGroup group)
    {
        if (!group.WarehouseId.HasValue)
        {
            return null;
        }

        var warehouseId = group.WarehouseId.Value;
        var selectionKey = group.SelectedShippingOptionId;

        if (!string.IsNullOrWhiteSpace(selectionKey) &&
            SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode))
        {
            if (optionId.HasValue && optionId.Value != Guid.Empty)
            {
                return orders.FirstOrDefault(o =>
                    o.WarehouseId == warehouseId &&
                    o.ShippingOptionId == optionId.Value);
            }

            if (!string.IsNullOrWhiteSpace(providerKey) && !string.IsNullOrWhiteSpace(serviceCode))
            {
                return orders.FirstOrDefault(o =>
                    o.WarehouseId == warehouseId &&
                    string.Equals(o.ShippingProviderKey, providerKey, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(o.ShippingServiceCode, serviceCode, StringComparison.OrdinalIgnoreCase));
            }
        }

        var warehouseOrders = orders.Where(o => o.WarehouseId == warehouseId).ToList();
        return warehouseOrders.Count == 1 ? warehouseOrders[0] : null;
    }

    private (decimal ShippingCost, string? ErrorMessage) ResolveGroupShippingCost(
        OrderGroup group,
        Invoice invoice,
        Order? matchingOrder,
        string effectiveStoreCurrency)
    {
        var selectionKey = group.SelectedShippingOptionId;
        var isDynamicExistingOrder = matchingOrder != null &&
            matchingOrder.ShippingOptionId == Guid.Empty &&
            !string.IsNullOrWhiteSpace(matchingOrder.ShippingProviderKey);

        if (group.AvailableShippingOptions == null || group.AvailableShippingOptions.Count == 0)
        {
            if (isDynamicExistingOrder)
            {
                return (0m, "Unable to recalculate live carrier shipping rate for your selected delivery method.");
            }

            return (matchingOrder?.ShippingCost ?? 0m, null);
        }

        var selectedOption = !string.IsNullOrWhiteSpace(selectionKey)
            ? group.AvailableShippingOptions.FirstOrDefault(o =>
                string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase))
            : null;

        if (selectedOption != null)
        {
            return (ConvertStoreToPresentmentCurrency(invoice, selectedOption.Cost, effectiveStoreCurrency), null);
        }

        // Never downgrade a dynamic carrier order (e.g., Express) to an unrelated cheapest flat-rate option
        if (isDynamicExistingOrder)
        {
            return (0m, "Unable to recalculate live carrier shipping rate for your selected delivery method.");
        }

        // If the existing order's selected option wasn't returned, preserve its existing shipping cost rather than downgrading
        if (matchingOrder != null && !string.IsNullOrWhiteSpace(selectionKey))
        {
            return (matchingOrder.ShippingCost, null);
        }

        var fallbackOption = group.AvailableShippingOptions.OrderBy(o => o.Cost).FirstOrDefault();
        if (fallbackOption == null)
        {
            return (matchingOrder?.ShippingCost ?? 0m, null);
        }

        return (ConvertStoreToPresentmentCurrency(invoice, fallbackOption.Cost, effectiveStoreCurrency), null);
    }

    private static bool HasValidMultiCurrencyExchangeRate(Invoice invoice)
    {
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ||
            string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return invoice.PricingExchangeRate is > 0m;
    }

    private decimal ConvertStoreToPresentmentCurrency(Invoice invoice, decimal storeAmount, string effectiveStoreCurrency)
    {
        var presentmentCurrency = string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? effectiveStoreCurrency
            : invoice.CurrencyCode;

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode))
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        if (string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        return currencyService.ConvertToPresentmentCurrency(
            storeAmount,
            invoice.PricingExchangeRate.Value,
            presentmentCurrency);
    }

    private decimal ConvertPresentmentToStoreCurrency(Invoice invoice, decimal presentmentAmount, string effectiveStoreCurrency)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveStoreCurrency
            : invoice.StoreCurrencyCode;

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode))
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        if (string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        return currencyService.Round(
            presentmentAmount * invoice.PricingExchangeRate.Value,
            storeCurrency);
    }

    private static async Task<IDisposable> AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken ct)
    {
        InvoiceLockEntry entry;
        lock (InvoiceLockTableGuard)
        {
            if (!InvoiceLocks.TryGetValue(invoiceId, out entry!))
            {
                entry = new InvoiceLockEntry();
                InvoiceLocks[invoiceId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
            return new InvoiceLockLease(invoiceId, entry);
        }
        catch
        {
            ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseInvoiceLockReference(Guid invoiceId, InvoiceLockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        var shouldDispose = false;
        lock (InvoiceLockTableGuard)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                InvoiceLocks.TryGetValue(invoiceId, out var current) &&
                ReferenceEquals(current, entry))
            {
                InvoiceLocks.TryRemove(invoiceId, out _);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private static bool HasPostPurchaseWindowMetadata(Invoice invoice) =>
        invoice.ExtendedData.ContainsKey(PostPurchaseWindowEndsKey) ||
        PostPurchaseInvoiceState.ReadHeldOrders(invoice.ExtendedData).Count > 0 ||
        (invoice.ExtendedData.TryGetValue(PostPurchaseEligibleKey, out var eligible) &&
         eligible != null &&
         Convert.ToBoolean(eligible.UnwrapJsonElement(), CultureInfo.InvariantCulture));

    private static bool IsFlaggedForManualReview(Invoice invoice) =>
        PostPurchaseInvoiceState.NeedsReview(invoice.ExtendedData);

    private static bool TryGetPostPurchaseWindowEnd(Invoice invoice, out DateTime endsAt)
    {
        endsAt = default;
        if (!invoice.ExtendedData.TryGetValue(PostPurchaseWindowEndsKey, out var endsAtValue) || endsAtValue == null)
        {
            return false;
        }

        if (endsAtValue is DateTime dateTime)
        {
            endsAt = dateTime.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                : dateTime.ToUniversalTime();
            return true;
        }

        var unwrapped = endsAtValue.UnwrapJsonElement();
        if (unwrapped is DateTime unwrappedDateTime)
        {
            endsAt = unwrappedDateTime.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(unwrappedDateTime, DateTimeKind.Utc)
                : unwrappedDateTime.ToUniversalTime();
            return true;
        }

        if (unwrapped is string endsAtString &&
            DateTime.TryParse(
                endsAtString,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            endsAt = parsed;
            return true;
        }

        return false;
    }

    private async Task ClearPostPurchaseMetadataAsync(Guid invoiceId, CancellationToken ct)
    {
        await UpdateInvoiceExtendedDataAsync(invoiceId, data =>
        {
            data.Remove(PostPurchaseEligibleKey);
            data.Remove(PostPurchaseWindowStartKey);
            data.Remove(PostPurchaseWindowEndsKey);
            data.Remove(PostPurchaseProviderAliasKey);
            data.Remove(PostPurchaseSavedMethodIdKey);
            data.Remove(PostPurchaseInvoiceState.HeldOrdersKey);
            data.Remove(PostPurchaseInvoiceState.EarlyFailuresKey);
            data.Remove(PostPurchasePendingVaultProviderKey);
        }, ct);
    }

    private async Task<MerchelloSettings> GetEffectiveStoreSettingsAsync(CancellationToken ct) =>
        _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello
            : _storeSettings;

    private static UpsellSuggestionDto MapSuggestionToDto(UpsellSuggestion s) => new()
    {
        UpsellRuleId = s.UpsellRuleId,
        Heading = s.Heading,
        Message = s.Message,
        CheckoutMode = s.CheckoutMode,
        DisplayStyles = s.DisplayStyles,
        Products = s.Products.Select(p => new UpsellProductDto
        {
            ProductId = p.ProductId,
            ProductRootId = p.ProductRootId,
            Name = p.Name,
            Description = SanitizeDescriptionToPlainText(p.Description),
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
            ImageUrl = p.Images.FirstOrDefault(),
            ProductTypeName = p.ProductTypeName,
            AvailableForPurchase = p.AvailableForPurchase,
            HasVariants = p.HasVariants,
            Variants = p.Variants?.Select(MapVariantToDto).ToList()
        }).ToList(),
    };

    private static UpsellVariantDto MapVariantToDto(UpsellVariant variant) => new()
    {
        ProductId = variant.ProductId,
        Name = variant.Name,
        Sku = variant.Sku,
        Price = variant.Price,
        FormattedPrice = variant.FormattedPrice,
        AvailableForPurchase = variant.AvailableForPurchase
    };

    private static StorefrontSavedMethodDto MapToStorefrontDto(SavedPaymentMethod method) => new()
    {
        Id = method.Id,
        ProviderAlias = method.ProviderAlias,
        MethodType = method.MethodType,
        CardBrand = method.CardBrand,
        Last4 = method.Last4,
        ExpiryFormatted = FormatExpiry(method.ExpiryMonth, method.ExpiryYear),
        IsExpired = IsExpired(method.ExpiryMonth, method.ExpiryYear),
        DisplayLabel = method.DisplayLabel,
        IsDefault = method.IsDefault,
    };

    private static string? FormatExpiry(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.FormatExpiry(month, year);

    private static bool IsExpired(int? month, int? year)
        => SavedPaymentMethodExpiryHelper.IsExpired(month, year);

    private async Task<Guid?> ResolveEffectiveInvoiceStoreIdAsync(
        Guid? invoiceStoreId,
        (Guid StoreId, string? StoreKey, bool IsDefault)? resolvedTarget,
        CancellationToken ct)
    {
        if (invoiceStoreId.HasValue && invoiceStoreId.Value != Guid.Empty)
        {
            return invoiceStoreId.Value;
        }

        if (resolvedTarget.HasValue && resolvedTarget.Value.StoreId != Guid.Empty)
        {
            return resolvedTarget.Value.StoreId;
        }

        if (multiStoreService != null)
        {
            var defaultStore = await multiStoreService.GetDefaultStoreAsync(ct);
            if (defaultStore != null)
            {
                return defaultStore.Id;
            }
        }

        return storeContext != null && storeContext.CurrentStoreId != Guid.Empty
            ? storeContext.CurrentStoreId
            : null;
    }
}


