using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The order file of release 2.14.2. It has no status and no paid amount of our own.
/// </summary>
internal static class Release2142Orders
{
    private static readonly string[] Headers =
    [
        "Name", "Email", "Created at", "Financial Status", "Fulfillment Status", "Cancelled at",
        "Currency", "Exchange Rate", "Shop Currency", "Shop Total",
        "Subtotal", "Shipping", "Taxes", "Total", "Discount Amount", "Refunded Amount",
        "Payment Method", "Shipping Method", "Tracking Number", "Tracking Company", "Tracking URL",
        "Merchello:FulfillmentsJson",
        "Lineitem quantity", "Lineitem name", "Lineitem price", "Lineitem sku",
        "Billing Name", "Billing Address1", "Billing City", "Billing Province", "Billing Country", "Billing Zip",
        "Shipping Name", "Shipping Address1", "Shipping City", "Shipping Province", "Shipping Country", "Shipping Zip",
        "Source"
    ];

    public static async Task<string> ExportAsync(ServiceTestFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var invoices = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
            .Include(i => i.Payments)
            .AsSplitQuery()
            .OrderBy(i => i.Id)
            .ToListAsync();
        return Release2142Csv.Write(Headers, invoices.SelectMany(MapInvoice));
    }

    private static IEnumerable<Dictionary<string, string?>> MapInvoice(Invoice inv)
    {
        var primaryOrder = inv.Orders?.FirstOrDefault();
        var productLines = inv.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
            .ToList() ?? [];

        var paidTotal = inv.Payments?.Where(p => p.PaymentSuccess && p.Amount > 0).Sum(p => p.Amount) ?? 0m;
        var refundedTotal = inv.Payments?.Where(p => p.PaymentSuccess && p.Amount < 0).Sum(p => Math.Abs(p.Amount)) ?? 0m;
        var financialStatus = refundedTotal >= inv.Total && inv.Total > 0 ? "refunded"
            : refundedTotal > 0 ? "partially_refunded"
            : paidTotal >= inv.Total ? "paid"
            : paidTotal > 0 ? "partially_paid"
            : "pending";
        var fulfillmentStatus = primaryOrder?.Status switch
        {
            OrderStatus.Completed or OrderStatus.Shipped => "fulfilled",
            OrderStatus.PartiallyShipped => "partial",
            _ => "unfulfilled"
        };

        var shipments = inv.Orders?.SelectMany(o => o.Shipments ?? []).ToList() ?? [];
        var entries = shipments.Select(s => new DataSyncFulfillmentEntry
        {
            ExternalId = s.ExtendedData.TryGetValue("DataSync:ExternalFulfillmentId", out var externalId) ? externalId.UnwrapJsonElement()?.ToString() : null,
            FulfilledAtUtc = s.ShippedDate ?? s.DateCreated,
            DeliveredAtUtc = s.ActualDeliveryDate,
            Status = s.Status.ToString(),
            TrackingNumber = s.TrackingNumber,
            TrackingCompany = s.Carrier,
            TrackingUrl = s.TrackingUrl,
            Items = (s.LineItems ?? [])
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
                .Select(li => new DataSyncFulfillmentLineItem { Sku = li.Sku, Name = li.Name, Quantity = Math.Max(1, li.Quantity) })
                .ToList()
        }).ToList();

        for (var i = 0; i < Math.Max(1, productLines.Count); i++)
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Name"] = inv.InvoiceNumber };
            if (i == 0)
            {
                row["Email"] = inv.BillingAddress?.Email;
                row["Created at"] = inv.DateCreated.ToString("O", CultureInfo.InvariantCulture);
                row["Financial Status"] = financialStatus;
                row["Fulfillment Status"] = fulfillmentStatus;
                row["Cancelled at"] = inv.DateCancelled?.ToString("O", CultureInfo.InvariantCulture);
                row["Currency"] = inv.CurrencyCode;
                row["Exchange Rate"] = inv.PricingExchangeRate?.ToString("0.########", CultureInfo.InvariantCulture);
                row["Shop Currency"] = inv.StoreCurrencyCode;
                row["Shop Total"] = inv.TotalInStoreCurrency is { } storeTotal ? Money(storeTotal) : null;
                row["Subtotal"] = Money(inv.AdjustedSubTotal);
                row["Shipping"] = Money(inv.Orders?.Sum(o => o.ShippingCost) ?? 0m);
                row["Taxes"] = Money(inv.Tax);
                row["Total"] = Money(inv.Total);
                row["Discount Amount"] = Money(inv.Discount);
                row["Refunded Amount"] = Money(refundedTotal);
                row["Payment Method"] = inv.Payments?.FirstOrDefault(p => p.PaymentSuccess && p.Amount > 0)?.PaymentMethod;
                row["Shipping Method"] = primaryOrder?.ShippingServiceName;
                row["Tracking Number"] = shipments.FirstOrDefault()?.TrackingNumber;
                row["Tracking Company"] = shipments.FirstOrDefault()?.Carrier;
                row["Tracking URL"] = shipments.FirstOrDefault()?.TrackingUrl;
                row["Merchello:FulfillmentsJson"] = entries.Count > 0 ? JsonSerializer.Serialize(entries, Release2142Products.JsonOptions) : null;
                row["Billing Name"] = inv.BillingAddress?.Name;
                row["Billing Address1"] = inv.BillingAddress?.AddressOne;
                row["Billing City"] = inv.BillingAddress?.TownCity;
                row["Billing Province"] = inv.BillingAddress?.CountyState?.RegionCode ?? inv.BillingAddress?.CountyState?.Name;
                row["Billing Country"] = inv.BillingAddress?.CountryCode;
                row["Billing Zip"] = inv.BillingAddress?.PostalCode;
                row["Shipping Name"] = inv.ShippingAddress?.Name;
                row["Shipping Address1"] = inv.ShippingAddress?.AddressOne;
                row["Shipping City"] = inv.ShippingAddress?.TownCity;
                row["Shipping Province"] = inv.ShippingAddress?.CountyState?.RegionCode ?? inv.ShippingAddress?.CountyState?.Name;
                row["Shipping Country"] = inv.ShippingAddress?.CountryCode;
                row["Shipping Zip"] = inv.ShippingAddress?.PostalCode;
                row["Source"] = inv.Channel;
            }

            if (i < productLines.Count)
            {
                row["Lineitem quantity"] = productLines[i].Quantity.ToString(CultureInfo.InvariantCulture);
                row["Lineitem name"] = productLines[i].Name;
                row["Lineitem price"] = Money(productLines[i].Amount);
                row["Lineitem sku"] = productLines[i].Sku;
            }

            yield return row;
        }
    }

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
