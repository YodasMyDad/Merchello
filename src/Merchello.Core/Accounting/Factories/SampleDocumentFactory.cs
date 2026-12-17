using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Accounting.Factories;

/// <summary>
/// Creates realistic sample <see cref="Invoice"/>, <see cref="Order"/>, <see cref="LineItem"/>,
/// and <see cref="Payment"/> models for Backoffice document template previews.
/// </summary>
public class SampleDocumentFactory
{
    public (Invoice Invoice, Order Order, Dictionary<Guid, string> WarehouseNames) CreateSampleInvoice(
        string currencyCode,
        string symbol)
    {
        var warehouseId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-SAMPLE-1042",
            PurchaseOrder = "PO-2026-884",
            CurrencyCode = currencyCode,
            CurrencySymbol = symbol,
            SubTotal = 148.00m,
            Discount = 10.00m,
            Tax = 27.60m,
            Total = 175.60m,
            DateCreated = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(14),
            BillingAddress = new Address
            {
                Name = "Alex Mercer",
                Company = "Northwind Retail Ltd",
                AddressOne = "42 Market Street",
                TownCity = "Manchester",
                PostalCode = "M1 1PW",
                Country = "United Kingdom",
                CountryCode = "GB",
                Email = "alex.mercer@example.com",
                Phone = "+44 161 555 0199"
            },
            ShippingAddress = new Address
            {
                Name = "Alex Mercer",
                Company = "Northwind Warehouse",
                AddressOne = "88 Logistics Park",
                TownCity = "Manchester",
                PostalCode = "M12 6AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            },
            Payments =
            [
                new Payment
                {
                    InvoiceId = invoiceId,
                    Amount = 175.60m,
                    CurrencyCode = currencyCode,
                    PaymentType = PaymentType.Payment,
                    PaymentSuccess = true,
                    DateCreated = DateTime.UtcNow
                }
            ]
        };

        var order = new Order
        {
            Id = orderId,
            InvoiceId = invoiceId,
            WarehouseId = warehouseId,
            ShippingCost = 10.00m,
            ShippingServiceName = "Express Tracked Courier",
            Status = OrderStatus.ReadyToFulfill,
            DateCreated = DateTime.UtcNow,
            LineItems =
            [
                new LineItem
                {
                    OrderId = orderId,
                    Sku = "MERCH-JACKET-M",
                    Name = "Heritage Canvas Field Jacket (Medium)",
                    Quantity = 1,
                    Amount = 110.00m,
                    LineItemType = LineItemType.Product,
                    IsTaxable = true,
                    TaxRate = 20m
                },
                new LineItem
                {
                    OrderId = orderId,
                    Sku = "MERCH-CAP-NVY",
                    Name = "Organic Cotton Twill Cap (Navy)",
                    Quantity = 2,
                    Amount = 19.00m,
                    LineItemType = LineItemType.Product,
                    IsTaxable = true,
                    TaxRate = 20m
                }
            ],
            Shipments =
            [
                new Shipment
                {
                    OrderId = orderId,
                    WarehouseId = warehouseId,
                    Carrier = "UPS",
                    TrackingNumber = "1Z999AA10123456784",
                    Status = ShipmentStatus.Shipped,
                    DateCreated = DateTime.UtcNow
                }
            ]
        };

        invoice.Orders = [order];
        var warehouses = new Dictionary<Guid, string> { [warehouseId] = "Main Fulfilment Centre" };
        return (invoice, order, warehouses);
    }
}
