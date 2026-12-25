using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Services;

public class OrdersDtoMapper(
    IPaymentService paymentService,
    ICurrencyService currencyService,
    ILocalityCatalog localityCatalog,
    IFulfilmentService fulfilmentService,
    IWarehouseService warehouseService) : IOrdersDtoMapper
{
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly ILocalityCatalog _localityCatalog = localityCatalog;
    private readonly IFulfilmentService _fulfilmentService = fulfilmentService;
    private readonly IWarehouseService _warehouseService = warehouseService;

    public Core.Locality.Models.Address MapDtoToAddress(AddressDto dto)
    {
        return new Core.Locality.Models.Address
        {
            Name = dto.Name,
            Company = dto.Company,
            AddressOne = dto.AddressOne,
            AddressTwo = dto.AddressTwo,
            TownCity = dto.TownCity,
            CountyState = new Core.Locality.Models.CountyState
            {
                Name = dto.CountyState,
                RegionCode = dto.RegionCode
            },
            PostalCode = dto.PostalCode,
            Country = dto.Country,
            CountryCode = dto.CountryCode,
            Email = dto.Email,
            Phone = dto.Phone
        };
    }

    public OrderListItemDto MapToListItem(Invoice invoice)
    {
        var orders = invoice.Orders?.ToList() ?? [];
        var payments = invoice.Payments?.ToList() ?? [];

        // Use centralized payment status calculation from PaymentService (includes store currency balance)
        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        var itemCount = GetItemCount(orders, li => li.LineItemType != LineItemType.Discount && li.LineItemType != LineItemType.PaymentFee);

        var fulfillmentStatus = GetFulfillmentStatus(orders);
        var deliveryStatus = GetDeliveryStatus(orders);
        var primaryCustomStatus = orders.FirstOrDefault(o => o.CustomOrderStatus != null)?.CustomOrderStatus;

        return new OrderListItemDto
        {
            Id = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            StoreId = invoice.StoreId,
            DateCreated = invoice.DateCreated,
            CustomerName = invoice.BillingAddress?.Name ?? "Unknown",
            Channel = invoice.Channel,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            StoreCurrencyCode = invoice.StoreCurrencyCode,
            StoreCurrencySymbol = _currencyService.GetCurrency(invoice.StoreCurrencyCode).Symbol,
            Total = invoice.Total,
            TotalInStoreCurrency = invoice.TotalInStoreCurrency,
            BalanceDue = paymentDetails.BalanceDue,
            BalanceDueInStoreCurrency = paymentDetails.BalanceDueInStoreCurrency,
            IsMultiCurrency = !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase),
            PaymentStatus = paymentDetails.Status,
            PaymentStatusDisplay = paymentDetails.StatusDisplay,
            PaymentStatusCssClass = paymentDetails.Status.GetPaymentStatusCssClass(),
            FulfillmentStatus = fulfillmentStatus,
            FulfillmentStatusCssClass = GetFulfillmentStatusCssClass(orders),
            IsCancelled = invoice.IsCancelled,
            ItemCount = itemCount,
            DeliveryStatus = deliveryStatus,
            DueDate = invoice.DueDate,
            IsOverdue = !invoice.IsCancelled &&
                        invoice.DueDate.HasValue &&
                        invoice.DueDate.Value < DateTime.UtcNow &&
                        paymentDetails.Status is not (InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack) &&
                        paymentDetails.TotalChargedBack <= 0m &&
                        paymentDetails.BalanceDue > 0,
            DaysUntilDue = invoice.DueDate.HasValue ? (int)(invoice.DueDate.Value.Date - DateTime.UtcNow.Date).TotalDays : null,
            SourceType = invoice.Source?.Type,
            SourceName = invoice.Source?.SourceName ?? invoice.Source?.DisplayName,
            MaxRiskScore = paymentDetails.MaxRiskScore,
            MaxRiskScoreSource = paymentDetails.MaxRiskScoreSource,
            RiskLevel = paymentDetails.RiskLevel,
            CustomOrderStatusId = primaryCustomStatus?.Id,
            CustomOrderStatusAlias = primaryCustomStatus?.Alias,
            CustomOrderStatusName = primaryCustomStatus?.Name,
            CustomOrderStatusColorHex = primaryCustomStatus?.ColorHex,
            Tags = invoice.Tags,
            IsArchived = invoice.IsArchived,
            ArchivedAtUtc = invoice.ArchivedAtUtc,
            IsGift = invoice.IsGift,
            HasCustomerNote = !string.IsNullOrWhiteSpace(invoice.CustomerNote) ||
                              !string.IsNullOrWhiteSpace(invoice.DeliveryInstructions) ||
                              !string.IsNullOrWhiteSpace(invoice.GiftMessage)
        };
    }

    public async Task<OrderDetailDto> MapToDetailAsync(
        Invoice invoice,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, string?> productImages,
        CancellationToken ct = default)
    {
        var orders = invoice.Orders?.ToList() ?? [];
        var payments = invoice.Payments?.ToList() ?? [];

        // Use centralized payment status calculation from PaymentService (includes store currency)
        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        var shippingCost = orders.Sum(o => o.ShippingCost);
        var isMultiCurrency = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                              !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                              !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase);
        decimal? shippingCostInStoreCurrency = null;
        if (isMultiCurrency)
        {
            var convertedOrders = orders.Select(o =>
                o.ShippingCostInStoreCurrency ??
                (invoice.PricingExchangeRate is > 0m
                    ? _currencyService.Round(o.ShippingCost * invoice.PricingExchangeRate.Value, invoice.StoreCurrencyCode)
                    : (decimal?)null)).ToList();

            if (convertedOrders.All(v => v.HasValue))
            {
                shippingCostInStoreCurrency = convertedOrders.Sum(v => v!.Value);
            }
        }
        var orderFulfilmentContexts = await ResolveOrderFulfilmentContextsAsync(orders, ct);

        // Get discount line items
        var discountLineItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();

        // The stored prices can hold tax that was not charged, or mix prices with and without tax
        var prices = ShownLinePrices.For(invoice, _currencyService);
        var charges = ShownInvoiceCharges.For(invoice, prices, _currencyService);
        decimal? ToStoreCurrency(decimal shown, decimal stored, decimal? storedInStoreCurrency) =>
            shown == stored
                ? storedInStoreCurrency
                : !isMultiCurrency
                    ? shown
                    : invoice.PricingExchangeRate is > 0m
                        ? _currencyService.Round(shown * invoice.PricingExchangeRate.Value, invoice.StoreCurrencyCode)
                        : null;

        // Map discount line items to DTOs for display (including type/value/reason/visibility from ExtendedData)
        var discounts = discountLineItems.Select(d => MapDiscountLineItem(d, prices)).ToList();

        // Map addresses with country name lookup
        var billingAddress = await MapAddressAsync(invoice.BillingAddress, ct);
        var shippingAddress = await MapAddressAsync(invoice.ShippingAddress, ct);

        var mappedOrders = orders
            .Select(o => MapFulfillmentOrder(
                o,
                invoice.IsCancelled,
                shippingOptionNames,
                productImages,
                orderFulfilmentContexts,
                paymentDetails.Status,
                prices))
            .ToList();

        var mergedExtendedData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (invoice.ExtendedData != null)
        {
            foreach (var kvp in invoice.ExtendedData)
            {
                if (kvp.Value != null)
                {
                    mergedExtendedData[kvp.Key] = kvp.Value.UnwrapJsonElement() ?? kvp.Value;
                }
            }
        }

        var mergedProtectedData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            if (order.ExtendedData != null)
            {
                foreach (var kvp in order.ExtendedData)
                {
                    if (kvp.Value != null && !mergedExtendedData.ContainsKey(kvp.Key))
                    {
                        mergedExtendedData[kvp.Key] = kvp.Value.UnwrapJsonElement() ?? kvp.Value;
                    }
                }
            }

            foreach (var kvp in order.GetProtectedExtendedData())
            {
                mergedProtectedData[kvp.Key] = kvp.Value;
            }
        }

        var isSettledOrInactive = paymentDetails.Status is InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack || invoice.IsCancelled;
        var balanceStatus = isSettledOrInactive
            ? (invoice.IsCancelled
                ? "Cancelled"
                : paymentDetails.Status == InvoicePaymentStatus.ChargedBack
                    ? Constants.StatusLabels.Payment.ChargedBack
                    : "Refunded")
            : (paymentDetails.BalanceDue, paymentDetails.CreditDue) switch
            {
                ( > 0, _) => "Underpaid",
                (_, > 0) => "Overpaid",
                _ => "Balanced"
            };
        var balanceStatusCssClass = isSettledOrInactive
            ? "balanced"
            : (paymentDetails.BalanceDue, paymentDetails.CreditDue) switch
            {
                ( > 0, _) => "underpaid",
                (_, > 0) => "overpaid",
                _ => "balanced"
            };
        var balanceStatusLabel = isSettledOrInactive
            ? ""
            : (paymentDetails.BalanceDue, paymentDetails.CreditDue) switch
            {
                ( > 0, _) => "Balance Due",
                (_, > 0) => "Credit Due",
                _ => ""
            };

        return new OrderDetailDto
        {
            Id = invoice.Id,
            CustomerId = invoice.CustomerId,
            InvoiceNumber = invoice.InvoiceNumber,
            DateCreated = invoice.DateCreated,
            Channel = invoice.Channel,
            PurchaseOrder = invoice.PurchaseOrder,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            StoreCurrencyCode = invoice.StoreCurrencyCode,
            StoreCurrencySymbol = _currencyService.GetCurrency(invoice.StoreCurrencyCode).Symbol,
            PricingExchangeRate = invoice.PricingExchangeRate,
            PricingExchangeRateSource = invoice.PricingExchangeRateSource,
            PricingExchangeRateTimestampUtc = invoice.PricingExchangeRateTimestampUtc,
            SubTotal = prices.SubTotal,
            DiscountTotal = prices.Discount,
            Discounts = discounts,
            ShippingCost = charges.Shipping,
            PaymentFee = invoice.PaymentFee == null && charges.PaymentFee == 0m ? null : charges.PaymentFee,
            Tax = invoice.Tax,
            PricesIncludeTax = invoice.PricesIncludeTax,
            AdjustmentsAfterTax = charges.AdjustmentsAfterTax,
            Total = invoice.Total,
            SubTotalInStoreCurrency = ToStoreCurrency(prices.SubTotal, invoice.SubTotal, invoice.SubTotalInStoreCurrency),
            DiscountTotalInStoreCurrency = ToStoreCurrency(prices.Discount, invoice.Discount, invoice.DiscountInStoreCurrency),
            ShippingCostInStoreCurrency = ToStoreCurrency(charges.Shipping, shippingCost, shippingCostInStoreCurrency),
            PaymentFeeInStoreCurrency = ToStoreCurrency(charges.PaymentFee, invoice.PaymentFee ?? 0m, invoice.PaymentFeeInStoreCurrency),
            TaxInStoreCurrency = invoice.TaxInStoreCurrency,
            AdjustmentsAfterTaxInStoreCurrency = ToStoreCurrency(charges.AdjustmentsAfterTax, 0m, null),
            TotalInStoreCurrency = invoice.TotalInStoreCurrency,
            AmountPaid = paymentDetails.NetPayment,
            TotalRefunded = paymentDetails.TotalRefunded,
            TotalChargedBack = paymentDetails.TotalChargedBack,
            TotalChargedBackInStoreCurrency = paymentDetails.TotalChargedBackInStoreCurrency,
            HasActiveDispute = paymentDetails.HasActiveDispute,
            BalanceDue = paymentDetails.BalanceDue,
            AmountPaidInStoreCurrency = paymentDetails.NetPaymentInStoreCurrency,
            BalanceDueInStoreCurrency = paymentDetails.BalanceDueInStoreCurrency,
            CreditDue = paymentDetails.CreditDue,
            CreditDueInStoreCurrency = paymentDetails.CreditDueInStoreCurrency,
            BalanceStatus = balanceStatus,
            BalanceStatusCssClass = balanceStatusCssClass,
            BalanceStatusLabel = balanceStatusLabel,
            PaymentStatus = paymentDetails.Status,
            PaymentStatusDisplay = paymentDetails.StatusDisplay,
            PaymentStatusCssClass = paymentDetails.Status.GetPaymentStatusCssClass(),
            CanRecordPayment = ManualPaymentRule.IsOffered(invoice, payments, paymentService),
            MaxRiskScore = paymentDetails.MaxRiskScore,
            MaxRiskScoreSource = paymentDetails.MaxRiskScoreSource,
            RiskLevel = paymentDetails.RiskLevel,
            TestModePaymentReferences = TestModePayments.GetReferences(invoice, payments),
            FulfillmentStatus = GetFulfillmentStatus(orders),
            FulfillmentStatusCssClass = GetFulfillmentStatusCssClass(orders),
            IsCancelled = invoice.IsCancelled,
            DateCancelled = invoice.DateCancelled,
            CancelledBy = invoice.CancelledBy,
            CancellationReason = invoice.CancellationReason,
            BillingAddress = billingAddress,
            ShippingAddress = shippingAddress,
            Orders = mappedOrders,
            Notes = invoice.Notes?.Select(n => new InvoiceNoteDto
            {
                Date = n.DateCreated,
                Text = n.Description ?? string.Empty,
                AuthorId = n.AuthorId,
                Author = n.Author,
                IsVisibleToCustomer = n.VisibleToCustomer
            }).ToList() ?? [],
            ItemCount = GetItemCount(orders, li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard or LineItemType.Addon),
            CanFulfill = !invoice.IsCancelled && mappedOrders.Any(o => o.CanFulfill),
            DueDate = invoice.DueDate,
            IsOverdue = !invoice.IsCancelled &&
                        invoice.DueDate.HasValue &&
                        invoice.DueDate.Value < DateTime.UtcNow &&
                        paymentDetails.Status is not (InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack) &&
                        paymentDetails.TotalChargedBack <= 0m &&
                        paymentDetails.BalanceDue > 0,
            DaysUntilDue = invoice.DueDate.HasValue ? (int)(invoice.DueDate.Value.Date - DateTime.UtcNow.Date).TotalDays : null,
            Source = invoice.Source != null ? new InvoiceSourceDto
            {
                Type = invoice.Source.Type,
                DisplayName = invoice.Source.DisplayName,
                SourceId = invoice.Source.SourceId,
                SourceName = invoice.Source.SourceName,
                ProtocolVersion = invoice.Source.ProtocolVersion,
                SessionId = invoice.Source.SessionId
            } : null,
            ExtendedData = mergedExtendedData,
            ProtectedExtendedData = mergedProtectedData,
            Tags = invoice.Tags,
            IsArchived = invoice.IsArchived,
            ArchivedAtUtc = invoice.ArchivedAtUtc,
            CustomerNote = invoice.CustomerNote,
            DeliveryInstructions = invoice.DeliveryInstructions,
            IsGift = invoice.IsGift,
            GiftMessage = invoice.GiftMessage,
            UtmSource = invoice.UtmSource,
            UtmMedium = invoice.UtmMedium,
            UtmCampaign = invoice.UtmCampaign,
            UtmTerm = invoice.UtmTerm,
            UtmContent = invoice.UtmContent,
            ClickId = invoice.ClickId,
            ReferringSite = invoice.ReferringSite,
            LandingPage = invoice.LandingPage,
            CanEdit = CanEditInvoiceForDetail(invoice, orders)
        };
    }

    private static bool CanEditInvoiceForDetail(Invoice invoice, List<Order> orders)
    {
        if (invoice.IsCancelled || orders.Any(o => o.Status == OrderStatus.Cancelled))
        {
            return false;
        }

        if (orders.Count == 0)
        {
            return true;
        }

        if (orders.All(o => o.Status is OrderStatus.Shipped or OrderStatus.Completed))
        {
            return false;
        }

        if (orders.Any(o => o.Shipments?.Any(s => s.Status is ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup) == true))
        {
            return false;
        }

        return true;
    }

    public AddressDto? MapAddress(Core.Locality.Models.Address? address)
    {
        if (address == null)
        {
            return null;
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    public ShipmentDetailDto MapToShipmentDetail(Shipment shipment, Dictionary<Guid, string?> productImages)
    {
        var isLocalPickup = shipment.ShipmentType == ShipmentType.LocalPickup;
        return new ShipmentDetailDto
        {
            Id = shipment.Id,
            OrderId = shipment.OrderId,
            InvoiceId = shipment.Order?.InvoiceId,
            InvoiceNumber = shipment.Order?.Invoice?.InvoiceNumber,
            ShipmentType = shipment.ShipmentType,
            IsLocalPickup = isLocalPickup,
            Status = shipment.Status,
            StatusLabel = shipment.Status.ToLabel(),
            StatusCssClass = shipment.Status.ToCssClass(),
            Carrier = shipment.Carrier,
            TrackingNumber = shipment.TrackingNumber,
            TrackingUrl = shipment.TrackingUrl,
            DateCreated = shipment.DateCreated,
            ShippedDate = shipment.ShippedDate,
            ActualDeliveryDate = shipment.ActualDeliveryDate,
            ReadyForPickupDate = shipment.ReadyForPickupDate,
            PickedUpDate = shipment.PickedUpDate,
            PickedUpBy = shipment.PickedUpBy,
            PickupConfirmedByUser = shipment.PickupConfirmedByUser,
            CanMarkAsShipped = !isLocalPickup && shipment.Status == ShipmentStatus.Preparing,
            CanMarkAsDelivered = !isLocalPickup && shipment.Status == ShipmentStatus.Shipped,
            CanMarkAsReadyForPickup = isLocalPickup && shipment.Status == ShipmentStatus.Preparing,
            CanMarkAsPickedUp = isLocalPickup && shipment.Status == ShipmentStatus.ReadyForPickup,
            CanCancel = shipment.Status is not (ShipmentStatus.Delivered or ShipmentStatus.PickedUp or ShipmentStatus.Cancelled),
            LineItems = shipment.LineItems?.Select(li => new ShipmentLineItemDto
            {
                Id = Guid.NewGuid(), // Generate new ID for the shipment line item reference
                LineItemId = li.Id,
                Sku = li.Sku,
                Name = li.Name,
                ProductRootName = li.GetProductRootName(),
                SelectedOptions = li.GetSelectedOptions()
                    .Select(o => new SelectedOptionDto
                    {
                        OptionName = o.OptionName,
                        ValueName = o.ValueName
                    }).ToList(),
                Quantity = li.Quantity,
                ImageUrl = li.ProductId.HasValue && productImages.TryGetValue(li.ProductId.Value, out var imageUrl) ? imageUrl : null
            }).ToList() ?? []
        };
    }

    public async Task<FulfillmentOrderLookupDto> MapToFulfillmentOrderLookupAsync(
        Order order,
        Invoice invoice,
        CancellationToken ct = default)
    {
        string? warehouseName = null;
        if (order.WarehouseId != Guid.Empty)
        {
            var warehouse = await _warehouseService.GetWarehouseByIdAsync(order.WarehouseId, ct);
            warehouseName = warehouse?.Name;
        }

        var itemCount = order.LineItems?
            .Where(li => li.LineItemType != LineItemType.Discount && li.LineItemType != LineItemType.PaymentFee)
            .Sum(li => li.Quantity) ?? 0;

        return new FulfillmentOrderLookupDto
        {
            Id = order.Id,
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            CustomerName = invoice.BillingAddress?.Name ?? string.Empty,
            CustomerEmail = invoice.BillingAddress?.Email,
            WarehouseId = order.WarehouseId,
            WarehouseName = warehouseName,
            Status = order.Status,
            StatusLabel = order.Status.ToLabel(),
            StatusCssClass = order.Status.ToCssClass(),
            CustomOrderStatusAlias = order.CustomOrderStatus?.Alias,
            CustomOrderStatusName = order.CustomOrderStatus?.Name,
            ItemCount = itemCount,
            ShippingCost = order.ShippingCost,
            CurrencyCode = invoice.CurrencyCode,
            DateCreated = order.DateCreated
        };
    }

    private async Task<AddressDto?> MapAddressAsync(Core.Locality.Models.Address? address, CancellationToken ct)
    {
        if (address == null)
        {
            return null;
        }

        // Look up country name from code if not set
        var countryName = address.Country;
        if (string.IsNullOrEmpty(countryName) && !string.IsNullOrEmpty(address.CountryCode))
        {
            countryName = await _localityCatalog.TryGetCountryNameAsync(address.CountryCode, ct);
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = countryName,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    private static FulfillmentOrderDto MapFulfillmentOrder(
        Order order,
        bool invoiceIsCancelled,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, string?> productImages,
        IReadOnlyDictionary<Guid, (string? WarehouseName, string? ProviderKey, string? ProviderName, SupplierDirectSubmissionTrigger SubmissionTrigger, string? PickupAddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> orderFulfilmentContexts,
        InvoicePaymentStatus invoicePaymentStatus,
        ShownLinePrices prices)
    {
        orderFulfilmentContexts.TryGetValue(order.Id, out var fulfilmentContext);

        var isLocalPickup = order.FulfillmentType == ShipmentType.LocalPickup;
        var effectiveProviderKey = isLocalPickup
            ? null
            : (order.FulfilmentProviderConfiguration?.ProviderKey ?? fulfilmentContext.ProviderKey);
        var effectiveProviderName = isLocalPickup
            ? null
            : (order.FulfilmentProviderConfiguration?.DisplayName ?? fulfilmentContext.ProviderName);
        var isSupplierDirect = !isLocalPickup && string.Equals(
            effectiveProviderKey,
            SupplierDirectProviderDefaults.ProviderKey,
            StringComparison.OrdinalIgnoreCase);
        var supplierDirectSubmissionTrigger = isSupplierDirect
            ? fulfilmentContext.SubmissionTrigger
            : SupplierDirectSubmissionTrigger.OnPaid;
        var isOrderClosed = invoiceIsCancelled ||
                            order.Status is OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.Shipped or OrderStatus.Completed;
        var canReleaseSupplierDirect = !isLocalPickup &&
                                       !isOrderClosed &&
                                       isSupplierDirect &&
                                       supplierDirectSubmissionTrigger == SupplierDirectSubmissionTrigger.ExplicitRelease &&
                                       string.IsNullOrWhiteSpace(order.FulfilmentProviderReference) &&
                                       invoicePaymentStatus == InvoicePaymentStatus.Paid;
        var canRetryFulfilment = !isLocalPickup &&
                                 !isOrderClosed &&
                                 !string.IsNullOrWhiteSpace(effectiveProviderKey) &&
                                 string.IsNullOrWhiteSpace(order.FulfilmentProviderReference) &&
                                 (order.Status == OrderStatus.FulfilmentFailed ||
                                  !string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage));

        var deliveryMethod = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
            ? order.ShippingServiceName
            : shippingOptionNames.TryGetValue(order.ShippingOptionId, out var name)
                ? name
                : order.ShippingOptionId == Guid.Empty
                    ? "No Shipping"
                    : "Unknown";

        var shippableLineItems = (order.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigitalLineItem(li))
            .ToList();
        var activeShippedOrPreparingByLineId = (order.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .SelectMany(s => s.LineItems ?? [])
            .GroupBy(li => li.Id)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var hasRemainingShippableItems = shippableLineItems.Any(li =>
            li.Quantity - activeShippedOrPreparingByLineId.GetValueOrDefault(li.Id) > 0);
        var canFulfillOrder = !invoiceIsCancelled &&
                              order.Status is not (OrderStatus.Cancelled or OrderStatus.OnHold or OrderStatus.AwaitingStock or OrderStatus.Shipped or OrderStatus.Completed) &&
                              hasRemainingShippableItems;

        var providerStatus = order.ExtendedData.TryGetValue("Fulfilment:ProviderStatus", out var statusObj)
            ? statusObj?.UnwrapJsonElement()?.ToString()
            : null;
        DateTime? statusUpdatedAt = null;
        if (order.ExtendedData.TryGetValue("Fulfilment:StatusUpdatedAt", out var updatedObj) &&
            DateTime.TryParse(
                updatedObj?.UnwrapJsonElement()?.ToString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedUpdatedAt))
        {
            statusUpdatedAt = parsedUpdatedAt;
        }

        var lineItems = order.LineItems?
            .Where(li => li.LineItemType == LineItemType.Product
                      || li.LineItemType == LineItemType.Custom
                      || li.LineItemType == LineItemType.GiftCard
                      || li.LineItemType == LineItemType.Addon)
            .ToList() ?? [];

        var parentLineItems = lineItems
            .Where(li => li.LineItemType != LineItemType.Addon)
            .ToList();

        var addonLineItems = lineItems
            .Where(li => li.LineItemType == LineItemType.Addon)
            .ToList();

        var addonsByParentId = addonLineItems
            .Select(addon => new { Addon = addon, ParentLineItemId = addon.GetParentLineItemId() })
            .Where(x => x.ParentLineItemId.HasValue)
            .GroupBy(x => x.ParentLineItemId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(x => x.Addon).ToList());

        var addonsByParentSku = addonLineItems
            .Where(addon =>
                !addon.GetParentLineItemId().HasValue &&
                !string.IsNullOrWhiteSpace(addon.DependantLineItemSku))
            .GroupBy(addon => addon.DependantLineItemSku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        var mappedLineItems = parentLineItems
            .Select(parentLineItem =>
            {
                List<LineItem> linkedAddons = [];
                if (addonsByParentId.TryGetValue(parentLineItem.Id, out var addonsById))
                {
                    linkedAddons.AddRange(addonsById);
                }

                if (!string.IsNullOrWhiteSpace(parentLineItem.Sku) &&
                    addonsByParentSku.TryGetValue(parentLineItem.Sku, out var addonsBySku))
                {
                    linkedAddons.AddRange(addonsBySku);
                }

                var childAddons = linkedAddons
                    .GroupBy(addon => addon.Id)
                    .Select(group => group.First())
                    .Select(addon => MapLineItem(addon, prices, productImages, parentLineItem.Sku, parentLineItem.Id, true, []))
                    .ToList();

                return MapLineItem(parentLineItem, prices, productImages, null, null, false, childAddons);
            })
            .ToList();

        var mappedAddonIds = mappedLineItems
            .SelectMany(lineItem => lineItem.ChildLineItems)
            .Select(lineItem => lineItem.Id)
            .ToHashSet();

        var orphanAddons = addonLineItems
            .Where(addon => !mappedAddonIds.Contains(addon.Id))
            .Select(addon => MapLineItem(
                addon,
                prices,
                productImages,
                addon.DependantLineItemSku,
                addon.GetParentLineItemId(),
                true,
                []))
            .ToList();

        if (orphanAddons.Count > 0)
        {
            mappedLineItems.AddRange(orphanAddons);
        }

        var statusLabel = order.Status.ToLabel();
        var statusCssClass = order.Status.ToCssClass();
        if (isLocalPickup)
        {
            if (order.Status == OrderStatus.Completed)
            {
                statusLabel = "Picked Up";
            }
            else if (order.Status == OrderStatus.Processing &&
                     order.Shipments?.Any(s => s.Status == ShipmentStatus.ReadyForPickup) == true)
            {
                statusLabel = "Ready for Pickup";
                statusCssClass = "ready-for-pickup";
            }
        }

        return new FulfillmentOrderDto
        {
            Id = order.Id,
            WarehouseId = order.WarehouseId,
            WarehouseName = fulfilmentContext.WarehouseName,
            Status = order.Status,
            StatusLabel = statusLabel,
            StatusCssClass = statusCssClass,
            FulfillmentType = order.FulfillmentType,
            IsLocalPickup = isLocalPickup,
            PickupAddressSummary = isLocalPickup ? fulfilmentContext.PickupAddressSummary : null,
            PickupInstructions = isLocalPickup ? fulfilmentContext.PickupInstructions : null,
            ExpectedReadyTimeLabel = isLocalPickup ? fulfilmentContext.ExpectedReadyTimeLabel : null,
            DeliveryMethod = deliveryMethod,
            ShippingCost = order.ShippingCost,
            LineItems = mappedLineItems,
            Shipments = order.Shipments?.Select(s => new ShipmentDto
            {
                Id = s.Id,
                ShipmentType = s.ShipmentType,
                IsLocalPickup = s.ShipmentType == ShipmentType.LocalPickup,
                Status = s.Status,
                StatusLabel = s.Status.ToLabel(),
                StatusCssClass = s.Status.ToCssClass(),
                TrackingNumber = s.TrackingNumber,
                TrackingUrl = s.TrackingUrl,
                Carrier = s.Carrier,
                ShippedDate = s.ShippedDate,
                ActualDeliveryDate = s.ActualDeliveryDate,
                ReadyForPickupDate = s.ReadyForPickupDate,
                PickedUpDate = s.PickedUpDate,
                PickedUpBy = s.PickedUpBy,
                PickupConfirmedByUser = s.PickupConfirmedByUser
            }).ToList() ?? [],

            // Fulfilment provider information
            FulfilmentProviderKey = effectiveProviderKey,
            FulfilmentProviderName = effectiveProviderName,
            FulfilmentProviderReference = order.FulfilmentProviderReference,
            FulfilmentSubmittedAt = order.FulfilmentSubmittedAt,
            FulfilmentErrorMessage = order.FulfilmentErrorMessage,
            FulfilmentRetryCount = order.FulfilmentRetryCount,
            SupplierDirectSubmissionTrigger = isSupplierDirect
                ? supplierDirectSubmissionTrigger.ToString()
                : null,
            CanFulfill = canFulfillOrder,
            CanReleaseSupplierDirect = canReleaseSupplierDirect,
            CanRetryFulfilment = canRetryFulfilment,
            FulfilmentNeedsConfirmation = !isLocalPickup && !isOrderClosed && UnclearSubmission.NeedsConfirmation(order),
            FulfilmentProviderStatus = providerStatus,
            FulfilmentStatusUpdatedAt = statusUpdatedAt,
            CustomOrderStatusId = order.CustomOrderStatusId,
            CustomOrderStatusAlias = order.CustomOrderStatus?.Alias,
            CustomOrderStatusName = order.CustomOrderStatus?.Name,
            CustomOrderStatusColorHex = order.CustomOrderStatus?.ColorHex,
            CanPlaceHold = !invoiceIsCancelled && order.CanBePutOnHold()
        };
    }

    private async Task<Dictionary<Guid, (string? WarehouseName, string? ProviderKey, string? ProviderName, SupplierDirectSubmissionTrigger SubmissionTrigger, string? PickupAddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)>> ResolveOrderFulfilmentContextsAsync(
        List<Order> orders,
        CancellationToken ct)
    {
        Dictionary<Guid, (string? WarehouseName, string? ProviderKey, string? ProviderName, SupplierDirectSubmissionTrigger SubmissionTrigger, string? PickupAddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> contexts = [];
        Dictionary<Guid, (string? WarehouseName, string? ProviderKey, string? ProviderName, SupplierDirectSubmissionTrigger SubmissionTrigger, string? PickupAddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> warehouseContexts = [];

        var warehouseIds = orders
            .Select(o => o.WarehouseId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        foreach (var warehouseId in warehouseIds)
        {
            var providerConfig = await _fulfilmentService.ResolveProviderForWarehouseAsync(warehouseId, ct);
            var providerKey = providerConfig?.ProviderKey;
            var providerName = providerConfig?.DisplayName;
            var submissionTrigger = SupplierDirectSubmissionTrigger.OnPaid;

            var warehouse = await _warehouseService.GetWarehouseByIdAsync(warehouseId, ct);
            var warehouseName = warehouse?.Name;
            var pickupAddressSummary = FormatWarehouseAddressSummary(warehouse?.Address);

            if (string.Equals(providerKey, SupplierDirectProviderDefaults.ProviderKey, StringComparison.OrdinalIgnoreCase) &&
                warehouse?.Supplier?.ExtendedData?.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var profileRaw) == true)
            {
                var profileJson = profileRaw.UnwrapJsonElement()?.ToString();
                var profile = SupplierDirectProfile.FromJson(profileJson);
                if (profile != null)
                {
                    submissionTrigger = profile.SubmissionTrigger;
                }
            }

            warehouseContexts[warehouseId] = (
                warehouseName,
                providerKey,
                providerName,
                submissionTrigger,
                pickupAddressSummary,
                warehouse?.PickupInstructions,
                warehouse?.ExpectedReadyTimeLabel);
        }

        foreach (var order in orders)
        {
            warehouseContexts.TryGetValue(order.WarehouseId, out var warehouseContext);
            var effectiveProviderKey = order.FulfillmentType == ShipmentType.LocalPickup
                ? null
                : (order.FulfilmentProviderConfiguration?.ProviderKey ?? warehouseContext.ProviderKey);
            var effectiveProviderName = order.FulfillmentType == ShipmentType.LocalPickup
                ? null
                : (order.FulfilmentProviderConfiguration?.DisplayName ?? warehouseContext.ProviderName);
            contexts[order.Id] = (
                warehouseContext.WarehouseName,
                effectiveProviderKey,
                effectiveProviderName,
                warehouseContext.SubmissionTrigger,
                warehouseContext.PickupAddressSummary,
                warehouseContext.PickupInstructions,
                warehouseContext.ExpectedReadyTimeLabel);
        }

        return contexts;
    }

    private static string? FormatWarehouseAddressSummary(Core.Locality.Models.Address? address)
    {
        if (address == null)
        {
            return null;
        }

        var parts = new[]
        {
            address.AddressOne,
            address.AddressTwo,
            address.TownCity,
            address.CountyState?.Name ?? address.CountyState?.RegionCode,
            address.PostalCode,
            address.Country ?? address.CountryCode
        }
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!.Trim());

        var summary = string.Join(", ", parts);
        return string.IsNullOrWhiteSpace(summary) ? null : summary;
    }

    private static DiscountLineItemDto MapDiscountLineItem(LineItem d, ShownLinePrices prices)
    {
        var type = DiscountValueType.FixedAmount;
        if (d.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj))
        {
            var unwrapped = typeObj.UnwrapJsonElement();
            if (unwrapped is DiscountValueType enumVal)
            {
                type = enumVal;
            }
            else if (unwrapped != null && Enum.TryParse<DiscountValueType>(unwrapped.ToString(), true, out var parsedType))
            {
                type = parsedType;
            }
        }

        var value = Math.Abs(d.Amount);
        if (d.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj))
        {
            try
            {
                value = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture);
            }
            catch
            {
                // Fall back to absolute amount
            }
        }

        string? reason = null;
        if (d.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.Reason, out var reasonObj))
        {
            reason = reasonObj.UnwrapJsonElement()?.ToString();
        }

        var isVisible = true;
        if (d.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.VisibleToCustomer, out var visibleObj))
        {
            var unwrapped = visibleObj.UnwrapJsonElement();
            if (unwrapped is bool b)
            {
                isVisible = b;
            }
            else if (bool.TryParse(unwrapped?.ToString(), out var parsedBool))
            {
                isVisible = parsedBool;
            }
        }

        return new DiscountLineItemDto
        {
            Id = d.Id,
            Name = d.Name,
            Amount = Math.Abs(prices.DiscountAmount(d, d.Amount)),
            Type = type,
            Value = value,
            Reason = reason,
            IsVisibleToCustomer = isVisible
        };
    }

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData != null &&
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var val) &&
        val.UnwrapJsonElement() is true or "true" or "True";

    private static LineItemDto MapLineItem(
        LineItem lineItem,
        ShownLinePrices prices,
        Dictionary<Guid, string?> productImages,
        string? parentLineItemSku,
        Guid? parentLineItemId,
        bool isAddon,
        List<LineItemDto> childLineItems)
    {
        var resolvedParentLineItemSku = parentLineItemSku ?? lineItem.DependantLineItemSku;
        var resolvedParentLineItemId = parentLineItemId ?? lineItem.GetParentLineItemId();
        var isProductLineItem = lineItem.LineItemType == LineItemType.Product;
        var imageUrl = isProductLineItem
                       && lineItem.ProductId.HasValue
                       && productImages.TryGetValue(lineItem.ProductId.Value, out var img)
            ? img
            : null;

        return new LineItemDto
        {
            Id = lineItem.Id,
            Sku = lineItem.Sku,
            Name = lineItem.Name,
            ProductRootName = isAddon ? lineItem.Name ?? string.Empty : lineItem.GetProductRootName(),
            SelectedOptions = isAddon
                ? []
                : lineItem.GetSelectedOptions()
                    .Select(o => new SelectedOptionDto
                    {
                        OptionName = o.OptionName,
                        ValueName = o.ValueName
                    }).ToList(),
            Quantity = lineItem.Quantity,
            Amount = prices.UnitPrice(lineItem),
            OriginalAmount = lineItem.OriginalAmount is { } originalAmount ? prices.Convert(lineItem, originalAmount) : null,
            ImageUrl = imageUrl,
            // Backend is single source of truth for calculated total
            CalculatedTotal = prices.LineTotal(lineItem),
            LineItemType = lineItem.LineItemType.ToString(),
            ChildLineItems = childLineItems,
            ParentLineItemSku = resolvedParentLineItemSku,
            ParentLineItemId = resolvedParentLineItemId,
            IsAddon = isAddon
        };
    }

    private static int GetItemCount(List<Order> orders, Func<LineItem, bool> predicate) =>
        orders.SelectMany(o => o.LineItems ?? []).Where(predicate).Sum(li => li.Quantity);

    private static string GetFulfillmentStatus(List<Order> orders)
    {
        if (!orders.Any()) return "Unfulfilled";

        var allShipped = orders.All(o => o.Status == OrderStatus.Shipped || o.Status == OrderStatus.Completed);
        if (allShipped) return "Fulfilled";

        var anyShipped = orders.Any(o =>
            o.Status == OrderStatus.Shipped ||
            o.Status == OrderStatus.PartiallyShipped ||
            o.Status == OrderStatus.Completed);
        if (anyShipped) return "Partial";

        var anyProcessing = orders.Any(o => o.Status == OrderStatus.Processing);
        if (anyProcessing) return "Processing";

        return "Unfulfilled";
    }

    private static string GetFulfillmentStatusCssClass(List<Order> orders)
    {
        var status = GetFulfillmentStatus(orders);
        return status.ToLowerInvariant();
    }

    private static string GetDeliveryStatus(List<Order> orders)
    {
        var hasTracking = orders.Any(o => o.Shipments?.Any(s => !string.IsNullOrEmpty(s.TrackingNumber)) == true);
        return hasTracking ? "Tracking added" : "";
    }
}
