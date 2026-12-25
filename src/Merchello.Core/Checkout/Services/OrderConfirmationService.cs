using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Builds order confirmation DTOs including line items, shipment summaries, payment status,
/// and instant digital download links for paid invoices.
/// </summary>
public class OrderConfirmationService(
    IInvoiceService invoiceService,
    ILocalityCatalog localityCatalog,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IPaymentService? paymentService = null,
    IDigitalProductService? digitalProductService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductService? productService = null,
    IMediaUrlResolver? mediaUrlResolver = null,
    ISubscriptionService? subscriptionService = null,
    ICustomerService? customerService = null,
    IOrderStatusLookupService? orderStatusLookupService = null,
    IWarehouseService? warehouseService = null) : IOrderConfirmationService
{
    private readonly MerchelloSettings _settings = settings.Value;

    /// <inheritdoc />
    public async Task<OrderConfirmationDto?> GetOrderConfirmationAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null)
        {
            return null;
        }

        var effectiveSettings = await GetEffectiveSettingsAsync(cancellationToken);
        var currencyCode = invoice.CurrencyCode ?? effectiveSettings.StoreCurrencyCode;
        var currencySymbol = invoice.CurrencySymbol ?? effectiveSettings.CurrencySymbol;

        List<CheckoutLineItemDto> lineItems = [];
        List<string> appliedDiscountCodes = [];
        HashSet<string> seenDiscountCodes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<Guid, string> lineItemProductNames = [];
        decimal totalShipping = 0;
        var hasDigitalLineItems = false;

        var prices = ShownLinePrices.For(invoice, currencyService, currencyCode);

        if (invoice.Orders != null)
        {
            foreach (var order in invoice.Orders)
            {
                totalShipping += order.ShippingCost;

                if (order.LineItems == null) continue;

                foreach (var li in order.LineItems.Where(l =>
                    l.LineItemType == LineItemType.Product ||
                    l.LineItemType == LineItemType.Custom ||
                    l.LineItemType == LineItemType.Addon ||
                    l.LineItemType == LineItemType.GiftCard ||
                    l.LineItemType == LineItemType.Discount))
                {
                    if (IsDigitalLineItem(li))
                    {
                        hasDigitalLineItems = true;
                    }

                    lineItemProductNames[li.Id] = li.GetProductRootName() ?? li.Name ?? string.Empty;

                    var isDiscount = li.LineItemType == LineItemType.Discount;
                    var unitPrice = isDiscount ? prices.DiscountAmount(li, li.Amount) : prices.UnitPrice(li);
                    var lineTotal = isDiscount ? prices.DiscountAmount(li, li.Quantity * li.Amount) : prices.LineTotal(li);
                    var imageUrl = li.ExtendedData?.GetValueOrDefault("ImageUrl").UnwrapJsonElement()?.ToString();
                    var productRootName = li.GetProductRootName();
                    var customProps = li.GetCustomProperties();
                    var selectedOptions = li.GetSelectedOptions()
                        .Select(o => new SelectedOptionDto
                        {
                            OptionName = o.OptionName,
                            ValueName = o.ValueName
                        }).ToList();

                    if (li.LineItemType == LineItemType.Discount &&
                        li.ExtendedData != null &&
                        li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var discountCodeObj))
                    {
                        var discountCode = discountCodeObj.UnwrapJsonElement()?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(discountCode) && seenDiscountCodes.Add(discountCode))
                        {
                            appliedDiscountCodes.Add(discountCode);
                        }
                    }

                    var isSubscription = li.ExtendedData != null &&
                                         li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var isSubObj) &&
                                         string.Equals(isSubObj.UnwrapJsonElement()?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                    var subInterval = isSubscription &&
                                      li.ExtendedData!.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingInterval, out var subIntObj)
                        ? subIntObj.UnwrapJsonElement()?.ToString()
                        : null;
                    int? subIntervalCount = isSubscription &&
                                            li.ExtendedData!.TryGetValue(Constants.ExtendedDataKeys.SubscriptionBillingIntervalCount, out var subCntObj) &&
                                            int.TryParse(subCntObj.UnwrapJsonElement()?.ToString(), out var parsedSubCnt) &&
                                            parsedSubCnt > 0
                        ? parsedSubCnt
                        : null;
                    int? subTrialDays = isSubscription &&
                                        li.ExtendedData!.TryGetValue(Constants.ExtendedDataKeys.SubscriptionTrialDays, out var subTrialObj) &&
                                        int.TryParse(subTrialObj.UnwrapJsonElement()?.ToString(), out var parsedTrial) &&
                                        parsedTrial > 0
                        ? parsedTrial
                        : null;

                    lineItems.Add(new CheckoutLineItemDto
                    {
                        Id = li.Id,
                        ProductId = li.ProductId,
                        Sku = li.Sku ?? "",
                        Name = li.Name ?? "",
                        ProductRootName = productRootName,
                        SelectedOptions = selectedOptions,
                        Quantity = li.Quantity,
                        UnitPrice = unitPrice,
                        LineTotal = lineTotal,
                        FormattedUnitPrice = currencyService.FormatAmount(unitPrice, currencyCode),
                        FormattedLineTotal = currencyService.FormatAmount(lineTotal, currencyCode),
                        DisplayUnitPrice = unitPrice,
                        DisplayLineTotal = lineTotal,
                        FormattedDisplayUnitPrice = currencyService.FormatAmount(unitPrice, currencyCode),
                        FormattedDisplayLineTotal = currencyService.FormatAmount(lineTotal, currencyCode),
                        DisplayUnitPriceWithAddons = unitPrice,
                        DisplayLineTotalWithAddons = lineTotal,
                        FormattedDisplayUnitPriceWithAddons = currencyService.FormatAmount(unitPrice, currencyCode),
                        FormattedDisplayLineTotalWithAddons = currencyService.FormatAmount(lineTotal, currencyCode),
                        TaxRate = li.TaxRate,
                        IsTaxable = li.IsTaxable,
                        LineItemType = li.LineItemType,
                        DependantLineItemSku = li.DependantLineItemSku,
                        ParentLineItemId = li.GetParentLineItemId()?.ToString(),
                        ImageUrl = imageUrl,
                        IsShippingDiscount = li.IsShippingDiscount(),
                        CustomProperties = customProps.Count > 0 ? customProps : null,
                        IsSubscription = isSubscription,
                        SubscriptionBillingInterval = subInterval,
                        SubscriptionBillingIntervalCount = subIntervalCount,
                        SubscriptionTrialDays = subTrialDays,
                        IsBackorder = li.GetIsBackorder(),
                        IsPreOrder = li.GetIsPreOrder(),
                        ExpectedReleaseDateUtc = li.GetExpectedReleaseDateUtc()
                    });
                }
            }
        }

        await PopulateLineItemImagesAsync(lineItems, cancellationToken);

        foreach (var lineItem in lineItems)
        {
            var displayUnitPriceWithAddons = lineItem.GetDisplayLineItemUnitPriceWithAddons(lineItems);
            var displayLineTotalWithAddons = lineItem.GetDisplayLineItemTotalWithAddons(lineItems);
            lineItem.DisplayUnitPriceWithAddons = displayUnitPriceWithAddons;
            lineItem.DisplayLineTotalWithAddons = displayLineTotalWithAddons;
            lineItem.FormattedDisplayUnitPriceWithAddons = currencyService.FormatAmount(displayUnitPriceWithAddons, currencyCode);
            lineItem.FormattedDisplayLineTotalWithAddons = currencyService.FormatAmount(displayLineTotalWithAddons, currencyCode);
        }

        var shippingOptionIds = invoice.Orders?
            .Where(o => o.ShippingOptionId != Guid.Empty)
            .Select(o => o.ShippingOptionId)
            .Distinct()
            .ToList() ?? [];

        var shippingOptionNames = shippingOptionIds.Count > 0
            ? (await invoiceService.GetShippingOptionNamesAsync(shippingOptionIds, cancellationToken)) ?? new Dictionary<Guid, string>()
            : new Dictionary<Guid, string>();

        var pickupWarehouseIds = invoice.Orders?
            .Where(o => o.FulfillmentType == ShipmentType.LocalPickup && o.WarehouseId != Guid.Empty)
            .Select(o => o.WarehouseId)
            .Distinct()
            .ToList() ?? [];

        Dictionary<Guid, Warehouse> pickupWarehouses = [];
        if (pickupWarehouseIds.Count > 0 && warehouseService != null)
        {
            foreach (var whId in pickupWarehouseIds)
            {
                var wh = await warehouseService.GetWarehouseByIdAsync(whId, cancellationToken);
                if (wh != null)
                {
                    pickupWarehouses[whId] = wh;
                }
            }
        }

        List<ShipmentSummaryDto> shipments = [];
        var isLocalPickupInvoice = false;
        if (invoice.Orders != null)
        {
            foreach (var order in invoice.Orders)
            {
                // A digital order has nothing to ship. Leaving it out of the shipment summaries lets the
                // confirmation present "Instant digital delivery" rather than a shipping address and a free
                // shipping line for goods that are downloaded.
                if (order.ShippingCost == 0m &&
                    string.Equals(order.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isPickup = order.FulfillmentType == ShipmentType.LocalPickup;
                if (isPickup)
                {
                    isLocalPickupInvoice = true;
                }

                pickupWarehouses.TryGetValue(order.WarehouseId, out var pickupWh);

                var methodName = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
                    ? order.ShippingServiceName
                    : isPickup
                        ? (pickupWh?.Name != null ? $"Local Pickup — {pickupWh.Name}" : "Local Pickup")
                        : shippingOptionNames.TryGetValue(order.ShippingOptionId, out var name)
                            ? name
                            : "Shipping";

                shipments.Add(new ShipmentSummaryDto
                {
                    ShippingMethodName = methodName,
                    DeliveryEstimate = isPickup ? pickupWh?.ExpectedReadyTimeLabel : null,
                    Cost = order.ShippingCost,
                    FormattedCost = currencyService.FormatAmount(order.ShippingCost, currencyCode),
                    IsLocalPickup = isPickup,
                    PickupWarehouseName = isPickup ? pickupWh?.Name : null,
                    PickupAddressSummary = isPickup && pickupWh != null
                        ? OrderStatusLookupService.FormatAddressOneLine(pickupWh.Address)
                        : null,
                    PickupInstructions = isPickup ? pickupWh?.PickupInstructions : null,
                    ExpectedReadyTimeLabel = isPickup ? pickupWh?.ExpectedReadyTimeLabel : null
                });
            }
        }

        var isTaxEstimated = false;
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxIsEstimated, out var isTaxEstimatedValue))
        {
            var rawEstimated = isTaxEstimatedValue.UnwrapJsonElement();
            if (rawEstimated is bool estimatedBool)
            {
                isTaxEstimated = estimatedBool;
            }
            else if (!string.IsNullOrWhiteSpace(rawEstimated?.ToString()) &&
                     bool.TryParse(rawEstimated.ToString(), out var parsedEstimated))
            {
                isTaxEstimated = parsedEstimated;
            }
        }

        var taxEstimationReason = invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.TaxEstimationReason, out var reasonValue)
            ? reasonValue.UnwrapJsonElement()?.ToString()
            : null;

        var paymentDetails = paymentService?.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = currencyCode
        });
        var paymentStatus = paymentDetails?.Status ?? ResolvePaymentStatus(invoice);
        var shownPayments = ShownPayments.For(invoice, paymentDetails, amount => currencyService.FormatAmount(amount, currencyCode));
        var isRefunded = paymentStatus == InvoicePaymentStatus.Refunded;

        // Populate instant digital download links only for active, fully paid invoices
        List<DownloadLinkDto> downloadLinks = [];
        if (digitalProductService != null &&
            !invoice.IsDeleted &&
            !invoice.IsCancelled &&
            paymentStatus == InvoicePaymentStatus.Paid)
        {
            var links = await digitalProductService.GetInvoiceDownloadsAsync(invoice.Id, cancellationToken);
            if (links.Count > 0)
            {
                var now = DateTime.UtcNow;
                downloadLinks = links.Select(link => new DownloadLinkDto
                {
                    Id = link.Id,
                    FileName = link.FileName,
                    DownloadUrl = link.DownloadUrl,
                    ExpiresUtc = link.ExpiresUtc,
                    ProductName = lineItemProductNames.TryGetValue(link.LineItemId, out var productName)
                        ? productName
                        : string.Empty,
                    MaxDownloads = link.MaxDownloads,
                    DownloadCount = link.DownloadCount,
                    RemainingDownloads = link.RemainingDownloads,
                    LastDownloadUtc = link.LastDownloadUtc,
                    IsExpired = link.ExpiresUtc.HasValue && link.ExpiresUtc < now,
                    IsDownloadLimitReached = link.MaxDownloads.HasValue && link.DownloadCount >= link.MaxDownloads
                }).ToList();
            }
        }

        var charges = ShownInvoiceCharges.For(invoice, prices, currencyService);
        var paymentFee = charges.PaymentFee;
        var effectiveSubTotal = prices.SubTotal;
        var effectiveDiscount = prices.Discount;

        List<SubscriptionListItemDto> subscriptions = [];
        if (subscriptionService != null && !invoice.IsDeleted)
        {
            subscriptions = await subscriptionService.GetByInvoiceIdAsync(invoice.Id, cancellationToken);
            foreach (var subscription in subscriptions)
            {
                // The buyer sees what they typed. The customer record can be somebody else's with the same address.
                subscription.CustomerName = invoice.BillingAddress.Name ?? string.Empty;
                subscription.CustomerEmail = invoice.BillingAddress.Email ?? string.Empty;
                if (OrderPlacedWithoutAccount.IsMarked(invoice))
                {
                    subscription.ShippingAddress = null;
                    subscription.SavedPaymentMethodId = null;
                    subscription.SavedPaymentMethodLabel = null;
                }
            }
        }

        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, effectiveSettings);

        var marketingConfirmationPending = false;
        if (customerService != null && invoice.CustomerId != Guid.Empty)
        {
            var customer = await customerService.GetByIdAsync(invoice.CustomerId, cancellationToken);
            marketingConfirmationPending = customer is
            {
                IsAnonymized: false,
                AcceptsMarketing: false,
                MarketingOptInLevel: MarketingOptInLevel.PendingConfirmation
            };
        }

        string? orderStatusUrl = null;
        if (orderStatusLookupService != null && !invoice.IsDeleted)
        {
            orderStatusUrl = await orderStatusLookupService.BuildOrderStatusUrlAsync(
                invoice,
                effectiveSettings.Store.WebsiteUrl,
                cancellationToken);
        }

        return new OrderConfirmationDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            OrderDate = invoice.DateCreated,
            CustomerEmail = invoice.BillingAddress.Email ?? "",
            BillingAddress = await MapAddressAsync(invoice.BillingAddress),
            ShippingAddress = await MapAddressAsync(invoice.ShippingAddress),
            LineItems = lineItems,

            SubTotal = effectiveSubTotal,
            FormattedSubTotal = currencyService.FormatAmount(effectiveSubTotal, currencyCode),
            Discount = effectiveDiscount,
            FormattedDiscount = currencyService.FormatAmount(effectiveDiscount, currencyCode),
            Shipping = charges.Shipping,
            FormattedShipping = currencyService.FormatAmount(charges.Shipping, currencyCode),
            PaymentFee = paymentFee,
            PaymentFeeTaxRate = (invoice.Orders ?? [])
                .SelectMany(o => o.LineItems ?? [])
                .FirstOrDefault(li => li is { LineItemType: LineItemType.PaymentFee, IsTaxable: true, TaxRate: > 0m })?.TaxRate,
            FormattedPaymentFee = currencyService.FormatAmount(paymentFee, currencyCode),
            AdjustmentsAfterTax = charges.AdjustmentsAfterTax,
            FormattedAdjustmentsAfterTax = currencyService.FormatAmount(charges.AdjustmentsAfterTax, currencyCode),
            Tax = invoice.Tax,
            IsTaxEstimated = isTaxEstimated,
            TaxEstimationReason = taxEstimationReason,
            IsTaxExempt = InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice),
            FormattedTax = currencyService.FormatAmount(invoice.Tax, currencyCode),
            Total = invoice.Total,
            FormattedTotal = currencyService.FormatAmount(invoice.Total, currencyCode),
            CurrencySymbol = currencySymbol,

            DisplayCurrencyCode = currencyCode,
            DisplayCurrencySymbol = currencySymbol,
            ExchangeRate = 1m,
            DisplaySubTotal = effectiveSubTotal,
            FormattedDisplaySubTotal = currencyService.FormatAmount(effectiveSubTotal, currencyCode),
            DisplayDiscount = effectiveDiscount,
            FormattedDisplayDiscount = currencyService.FormatAmount(effectiveDiscount, currencyCode),
            DisplayShipping = charges.Shipping,
            FormattedDisplayShipping = currencyService.FormatAmount(charges.Shipping, currencyCode),
            ShippingIncludingTax = charges.Shipping == totalShipping ? null : Math.Max(charges.Shipping, totalShipping),
            DisplayPaymentFee = paymentFee,
            FormattedDisplayPaymentFee = currencyService.FormatAmount(paymentFee, currencyCode),
            DisplayAdjustmentsAfterTax = charges.AdjustmentsAfterTax,
            FormattedDisplayAdjustmentsAfterTax = currencyService.FormatAmount(charges.AdjustmentsAfterTax, currencyCode),
            DisplayTax = invoice.Tax,
            FormattedDisplayTax = currencyService.FormatAmount(invoice.Tax, currencyCode),
            DisplayTotal = invoice.Total,
            FormattedDisplayTotal = currencyService.FormatAmount(invoice.Total, currencyCode),
            PricesIncludeTax = invoice.PricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,

            Shipments = shipments,
            PaymentMethod = shownPayments.PaymentMethod,
            Payments = shownPayments.Payments,
            RefundedAmount = shownPayments.Refunded,
            FormattedRefundedAmount = currencyService.FormatAmount(shownPayments.Refunded, currencyCode),
            AmountDue = shownPayments.AmountDue,
            FormattedAmountDue = currencyService.FormatAmount(shownPayments.AmountDue, currencyCode),
            PurchaseOrder = invoice.PurchaseOrder,
            HasDigitalProducts = hasDigitalLineItems || downloadLinks.Count > 0,
            DownloadLinks = downloadLinks,

            EffectiveShippingTaxRate = invoice.ExtendedData.TryGetValue(
                Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var rateValue) &&
                DecimalConversionExtensions.TryConvertToDecimal(rateValue, out var parsedRate)
                ? parsedRate
                : null,

            IsCancelled = invoice.IsCancelled,
            CancellationReason = invoice.CancellationReason,
            IsRefunded = isRefunded,
            AppliedDiscountCodes = appliedDiscountCodes,
            Subscriptions = subscriptions,
            MarketingConfirmationPending = marketingConfirmationPending,
            CustomerNote = invoice.CustomerNote,
            DeliveryInstructions = invoice.DeliveryInstructions,
            IsGift = invoice.IsGift,
            GiftMessage = invoice.GiftMessage,
            OrderStatusUrl = orderStatusUrl,
            IsLocalPickup = isLocalPickupInvoice
        };
    }

    private async Task<MerchelloSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    private static InvoicePaymentStatus ResolvePaymentStatus(Invoice invoice)
    {
        if (invoice.Total <= 0m)
        {
            return invoice.Payments?.Any(p => p.PaymentSuccess) == true
                ? InvoicePaymentStatus.Paid
                : InvoicePaymentStatus.Unpaid;
        }

        var totalRefunded = invoice.Payments?
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
            .Sum(p => Math.Abs(p.Amount)) ?? 0m;

        var totalChargedBack = invoice.Payments?
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount)) ?? 0m;

        var totalPaid = invoice.Payments?
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount) ?? 0m;

        var totalAuthorized = invoice.Payments?
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Authorized)
            .Sum(p => p.Amount) ?? 0m;

        var netPaid = totalPaid - totalRefunded - totalChargedBack;
        if (totalChargedBack > 0m)
        {
            return InvoicePaymentStatus.ChargedBack;
        }

        if (totalRefunded >= invoice.Total || (totalRefunded > 0m && netPaid <= 0m))
        {
            return InvoicePaymentStatus.Refunded;
        }

        if (netPaid >= invoice.Total)
        {
            return InvoicePaymentStatus.Paid;
        }

        if (netPaid > 0m)
        {
            return InvoicePaymentStatus.PartiallyPaid;
        }

        return totalAuthorized > 0m ? InvoicePaymentStatus.Authorized : InvoicePaymentStatus.Unpaid;
    }

    private static bool IsDigitalLineItem(LineItem li)
    {
        if (!li.ExtendedData.TryGetValue("IsDigital", out var value))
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

    private async Task PopulateLineItemImagesAsync(
        List<CheckoutLineItemDto> lineItems,
        CancellationToken cancellationToken)
    {
        if (lineItems.Count == 0)
        {
            return;
        }

        foreach (var item in lineItems)
        {
            if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                item.ImageUrl = ResolveImageUrl(item.ImageUrl);
            }
        }

        if (productService == null)
        {
            return;
        }

        var missingProductIds = lineItems
            .Where(item => string.IsNullOrWhiteSpace(item.ImageUrl) &&
                           item.ProductId is Guid pid &&
                           pid != Guid.Empty)
            .Select(item => item.ProductId!.Value)
            .Distinct()
            .ToList();

        if (missingProductIds.Count == 0)
        {
            return;
        }

        var imagesByProductId = await productService.GetProductImagesAsync(missingProductIds, cancellationToken);
        if (imagesByProductId == null || imagesByProductId.Count == 0)
        {
            return;
        }

        foreach (var item in lineItems)
        {
            if (string.IsNullOrWhiteSpace(item.ImageUrl) &&
                item.ProductId is Guid productId &&
                imagesByProductId.TryGetValue(productId, out var rawImage))
            {
                item.ImageUrl = ResolveImageUrl(rawImage);
            }
        }
    }

    private string? ResolveImageUrl(string? rawImage)
    {
        if (string.IsNullOrWhiteSpace(rawImage))
        {
            return null;
        }

        var trimmed = rawImage.Trim();
        if (trimmed.Contains('\\'))
        {
            return null;
        }

        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        return mediaUrlResolver?.ResolveMediaUrl(trimmed);
    }

    private async Task<AddressDto> MapAddressAsync(Locality.Models.Address address)
    {
        var countryName = address.Country;
        if (string.IsNullOrEmpty(countryName) && !string.IsNullOrEmpty(address.CountryCode))
        {
            countryName = await localityCatalog.TryGetCountryNameAsync(address.CountryCode);
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = string.IsNullOrWhiteSpace(address.CountyState.Name)
                ? address.CountyState.RegionCode
                : address.CountyState.Name,
            RegionCode = address.CountyState.RegionCode,
            PostalCode = address.PostalCode,
            Country = countryName,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }
}
