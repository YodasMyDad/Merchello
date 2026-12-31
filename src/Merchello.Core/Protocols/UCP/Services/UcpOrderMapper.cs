using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Authoritative UCP v2026-08-25 Order serializer shared by <see cref="UCPProtocolAdapter"/>
/// and <see cref="Handlers.UcpOrderWebhookHandler"/> to guarantee identical REST and webhook order payloads.
/// </summary>
public class UcpOrderMapper(ICurrencyService currencyService) : IUcpOrderMapper
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public JsonObject MapInvoiceToUcpOrder(
        Invoice invoice,
        string protocolVersion,
        string publicBaseUrl,
        MerchelloStoreRuntimeSettings? runtimeSettings = null)
    {
        var currency = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? "USD" : invoice.CurrencyCode.Trim().ToUpperInvariant();
        var orders = invoice.Orders?.ToList() ?? [];

        var productLineItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Product)
            .ToList();

        var prices = ShownLinePrices.For(invoice, currencyService, currency);
        var mappedLineItems = productLineItems.Select(li =>
        {
            var fulfilledQty = GetFulfilledQuantity(li, orders);
            var activeQty = Math.Max(0, li.Quantity);
            var status = DetermineOrderLineItemStatus(activeQty, fulfilledQty);

            var unitPriceMinor = currencyService.ToMinorUnits(li.Amount, currency);
            var subtotalMinor = currencyService.ToMinorUnits(li.Amount * activeQty, currency);
            // Only sent when the stored prices do not all add up the way the totals do.
            long? displayPriceMinor = prices.NeedsDisplayPrices ? currencyService.ToMinorUnits(prices.UnitPrice(li), currency) : null;
            long? displaySubtotalMinor = prices.NeedsDisplayPrices && activeQty > 0 ? currencyService.ToMinorUnits(prices.LineTotal(li), currency) : null;

            var imageUrl = li.ExtendedData.TryGetValue("ImageUrl", out var imgObj)
                ? imgObj.UnwrapJsonElement()?.ToString()
                : null;

            return new
            {
                id = li.Id.ToString(),
                item = new
                {
                    id = (li.ProductId ?? li.Id).ToString(),
                    title = li.Name ?? li.Sku ?? "Item",
                    price = unitPriceMinor,
                    display_price = displayPriceMinor,
                    image_url = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl
                },
                quantity = new
                {
                    original = activeQty,
                    total = activeQty,
                    fulfilled = fulfilledQty
                },
                totals = new object[]
                {
                    new { type = "subtotal", amount = subtotalMinor },
                    new { type = "total", amount = subtotalMinor }
                },
                display_subtotal = displaySubtotalMinor,
                status
            };
        }).ToList();

        var expectations = BuildExpectations(invoice, orders);
        var events = BuildFulfillmentEvents(orders);
        var adjustments = BuildAdjustments(invoice, currency);
        var totals = BuildOrderTotals(invoice, currency);

        var permalinkUrl = StoreUrlHelper.BuildStorefrontUrl(publicBaseUrl, $"/order/{invoice.Id}");

        var payload = new
        {
            ucp = new UcpMetadata
            {
                Version = protocolVersion,
                Status = "success",
                Capabilities = new Dictionary<string, List<UcpResponseCapability>>(StringComparer.Ordinal)
                {
                    [UcpCapabilityNames.Order] = [new UcpResponseCapability { Version = protocolVersion }]
                }
            },
            id = invoice.Id.ToString(),
            label = string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ? null : invoice.InvoiceNumber,
            checkout_id = invoice.Source?.SessionId ?? invoice.Id.ToString(),
            permalink_url = permalinkUrl,
            currency,
            line_items = mappedLineItems,
            fulfillment = new
            {
                expectations,
                events
            },
            adjustments = adjustments.Count > 0 ? adjustments : null,
            totals
        };

        return JsonSerializer.SerializeToNode(payload, SerializerOptions) as JsonObject
               ?? new JsonObject();
    }

    private static List<object> BuildExpectations(Invoice invoice, IReadOnlyList<Order> orders)
    {
        var destination = MapPostalAddress(invoice.ShippingAddress);
        var expectations = new List<object>();

        foreach (var order in orders)
        {
            var items = (order.LineItems ?? [])
                .Where(li => li.LineItemType == LineItemType.Product && li.Quantity > 0)
                .Select(li => new { id = li.Id.ToString(), quantity = li.Quantity })
                .ToList();

            if (items.Count == 0)
            {
                continue;
            }

            var allDigital = (order.LineItems ?? [])
                .Where(li => li.LineItemType == LineItemType.Product)
                .All(IsDigitalLineItem);

            expectations.Add(new
            {
                id = $"exp_{order.Id:N}",
                line_items = items,
                method_type = allDigital ? "digital" : ProtocolFulfillmentTypes.Shipping,
                destination,
                description = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
                    ? order.ShippingServiceName
                    : (allDigital ? "Digital delivery" : "Standard shipping"),
                fulfillable_on = order.Status == OrderStatus.AwaitingStock ? null : "now"
            });
        }

        return expectations;
    }

    private static List<object> BuildFulfillmentEvents(IReadOnlyList<Order> orders)
    {
        var events = new List<object>();

        foreach (var order in orders)
        {
            if (order.Shipments == null)
            {
                continue;
            }

            foreach (var shipment in order.Shipments)
            {
                var lineItems = (shipment.LineItems ?? [])
                    .Where(li => li.Quantity > 0)
                    .Select(li => new { id = li.Id.ToString(), quantity = li.Quantity })
                    .ToList();

                // Fallback to order product line items if shipment line items were not separately attached
                if (lineItems.Count == 0)
                {
                    lineItems = (order.LineItems ?? [])
                        .Where(li => li.LineItemType == LineItemType.Product && li.Quantity > 0)
                        .Select(li => new { id = li.Id.ToString(), quantity = li.Quantity })
                        .ToList();
                }

                var eventType = MapShipmentStatusToEventType(shipment.Status);
                var occurredAt = (shipment.ActualDeliveryDate ?? shipment.ShippedDate ?? shipment.DateCreated)
                    .ToUniversalTime()
                    .ToString("O");

                events.Add(new
                {
                    id = $"evt_{shipment.Id:N}",
                    occurred_at = occurredAt,
                    type = eventType,
                    line_items = lineItems,
                    tracking_number = string.IsNullOrWhiteSpace(shipment.TrackingNumber) ? null : shipment.TrackingNumber,
                    tracking_url = string.IsNullOrWhiteSpace(shipment.TrackingUrl) ? null : shipment.TrackingUrl,
                    carrier = string.IsNullOrWhiteSpace(shipment.Carrier) ? null : shipment.Carrier,
                    description = BuildShipmentDescription(shipment, eventType)
                });
            }
        }

        return events;
    }

    private List<object> BuildAdjustments(Invoice invoice, string currency)
    {
        var adjustments = new List<object>();
        if (invoice.Payments == null)
        {
            return adjustments;
        }

        foreach (var payment in invoice.Payments)
        {
            if (payment.PaymentType is not (PaymentType.Refund or PaymentType.PartialRefund))
            {
                continue;
            }

            var absMinor = Math.Abs(currencyService.ToMinorUnits(payment.Amount, currency));
            if (absMinor == 0)
            {
                continue;
            }

            adjustments.Add(new
            {
                id = $"adj_{payment.Id:N}",
                type = ProtocolAdjustmentTypes.Refund,
                occurred_at = payment.DateCreated.ToUniversalTime().ToString("O"),
                status = payment.PaymentSuccess ? "completed" : "failed",
                totals = new object[]
                {
                    new { type = "total", amount = -absMinor }
                },
                description = !string.IsNullOrWhiteSpace(payment.RefundReason)
                    ? payment.RefundReason
                    : (!string.IsNullOrWhiteSpace(payment.Description) ? payment.Description : "Order refund")
            });
        }

        return adjustments;
    }

    /// <summary>The same rows as in the completed checkout.</summary>
    private List<object> BuildOrderTotals(Invoice invoice, string currency) =>
        [.. UcpCompletedCheckout.MapTotals(invoice, currency, currencyService).Breakdown!
            .Select(row => new { type = row.Type, amount = row.Amount, display_text = row.Label })];

    private static int GetFulfilledQuantity(LineItem lineItem, IReadOnlyList<Order> orders)
    {
        // Only count shipments that have actually been handed to carrier / delivered (exclude Preparing & Cancelled)
        var shipped = orders
            .Where(o => o.Shipments != null)
            .SelectMany(o => o.Shipments!)
            .Where(s => s.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.PickedUp && s.LineItems != null)
            .SelectMany(s => s.LineItems!)
            .Where(sli => sli.Id == lineItem.Id || (!string.IsNullOrEmpty(lineItem.Sku) && sli.Sku == lineItem.Sku))
            .Sum(sli => sli.Quantity);

        return Math.Min(Math.Max(0, lineItem.Quantity), shipped);
    }

    private static string DetermineOrderLineItemStatus(int totalQuantity, int fulfilledQuantity)
    {
        if (totalQuantity <= 0)
        {
            return ProtocolOrderLineItemStatuses.Removed;
        }

        if (fulfilledQuantity >= totalQuantity)
        {
            return ProtocolOrderLineItemStatuses.Fulfilled;
        }

        if (fulfilledQuantity > 0)
        {
            return ProtocolOrderLineItemStatuses.Partial;
        }

        return ProtocolOrderLineItemStatuses.Processing;
    }

    private static string MapShipmentStatusToEventType(ShipmentStatus status) => status switch
    {
        ShipmentStatus.Preparing => ProtocolFulfillmentEventTypes.Processing,
        ShipmentStatus.ReadyForPickup => ProtocolFulfillmentEventTypes.Processing,
        ShipmentStatus.Shipped => ProtocolFulfillmentEventTypes.Shipped,
        ShipmentStatus.Delivered or ShipmentStatus.PickedUp => ProtocolFulfillmentEventTypes.Delivered,
        ShipmentStatus.Cancelled => ProtocolFulfillmentEventTypes.Canceled,
        _ => ProtocolFulfillmentEventTypes.Processing
    };

    private static string BuildShipmentDescription(Shipment shipment, string eventType)
    {
        if (shipment.ShipmentType == ShipmentType.LocalPickup)
        {
            return shipment.Status switch
            {
                ShipmentStatus.ReadyForPickup => "order ready for local pickup",
                ShipmentStatus.PickedUp => "order picked up in store",
                ShipmentStatus.Cancelled => "local pickup canceled",
                _ => "local pickup preparing"
            };
        }

        var carrierPrefix = !string.IsNullOrWhiteSpace(shipment.Carrier) ? $"{shipment.Carrier} " : string.Empty;
        return eventType switch
        {
            ProtocolFulfillmentEventTypes.Delivered => $"{carrierPrefix}shipment delivered".Trim(),
            ProtocolFulfillmentEventTypes.Shipped => $"{carrierPrefix}shipment dispatched".Trim(),
            ProtocolFulfillmentEventTypes.Canceled => $"{carrierPrefix}shipment canceled".Trim(),
            _ => $"{carrierPrefix}shipment preparing".Trim()
        };
    }

    internal static bool IsDigitalLineItem(LineItem li)
    {
        if (!li.ExtendedData.TryGetValue("IsDigital", out var val))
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

    private static object MapPostalAddress(Address address)
    {
        var nameParts = (address.Name ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return new
        {
            first_name = nameParts.Length > 0 ? nameParts[0] : null,
            last_name = nameParts.Length > 1 ? nameParts[1] : null,
            street_address = string.IsNullOrWhiteSpace(address.AddressOne) ? null : address.AddressOne,
            extended_address = string.IsNullOrWhiteSpace(address.AddressTwo) ? null : address.AddressTwo,
            address_locality = string.IsNullOrWhiteSpace(address.TownCity) ? null : address.TownCity,
            address_region = !string.IsNullOrWhiteSpace(address.CountyState.RegionCode)
                ? address.CountyState.RegionCode
                : (string.IsNullOrWhiteSpace(address.CountyState.Name) ? null : address.CountyState.Name),
            postal_code = string.IsNullOrWhiteSpace(address.PostalCode) ? null : address.PostalCode,
            address_country = string.IsNullOrWhiteSpace(address.CountryCode) ? null : address.CountryCode,
            phone_number = string.IsNullOrWhiteSpace(address.Phone) ? null : address.Phone
        };
    }
}
