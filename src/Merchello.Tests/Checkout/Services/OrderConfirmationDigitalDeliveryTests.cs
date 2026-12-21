using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// The confirmation page decides between "Shipping address / Shipping method" and "Instant digital delivery"
/// from the shipment summaries, so a digital order must never be reported as a shipment.
/// </summary>
public class OrderConfirmationDigitalDeliveryTests
{
    [Fact]
    public async Task DigitalOnlyOrder_HasNoShipmentSummaries_SoConfirmationShowsDigitalDelivery()
    {
        var invoice = CreateInvoice(CreateOrder("digital", "Digital delivery", 0m, isDigital: true));

        var confirmation = await CreateService(invoice).GetOrderConfirmationAsync(invoice.Id);

        confirmation.ShouldNotBeNull();
        confirmation.HasDigitalProducts.ShouldBeTrue();
        confirmation.Shipments.ShouldBeEmpty();
        confirmation.Shipping.ShouldBe(0m);
    }

    [Fact]
    public async Task MixedOrder_ReportsOnlyThePhysicalShipment()
    {
        var invoice = CreateInvoice(
            CreateOrder("flat-rate", "Royal Mail 1st Class", 4.99m, isDigital: false),
            CreateOrder("digital", "Digital delivery", 0m, isDigital: true));

        var confirmation = await CreateService(invoice).GetOrderConfirmationAsync(invoice.Id);

        confirmation.ShouldNotBeNull();
        confirmation.HasDigitalProducts.ShouldBeTrue();
        confirmation.Shipments.Count.ShouldBe(1);
        confirmation.Shipments[0].ShippingMethodName.ShouldBe("Royal Mail 1st Class");
        confirmation.Shipping.ShouldBe(4.99m);
    }

    private static OrderConfirmationService CreateService(Invoice invoice)
    {
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var currencyService = new Mock<ICurrencyService>();
        currencyService
            .Setup(c => c.FormatAmount(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string _) => amount.ToString("0.00"));

        return new OrderConfirmationService(
            invoiceService.Object,
            new Mock<ILocalityCatalog>().Object,
            currencyService.Object,
            Options.Create(new MerchelloSettings()));
    }

    private static Invoice CreateInvoice(params Order[] orders) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "INV-2001",
        CurrencyCode = "GBP",
        CurrencySymbol = "£",
        Orders = [.. orders]
    };

    private static Order CreateOrder(string providerKey, string serviceName, decimal shippingCost, bool isDigital) => new()
    {
        Id = Guid.NewGuid(),
        ShippingProviderKey = providerKey,
        ShippingServiceName = serviceName,
        ShippingCost = shippingCost,
        LineItems =
        [
            new LineItem
            {
                Id = Guid.NewGuid(),
                Name = isDigital ? "Print file" : "Classic Backpack",
                Sku = isDigital ? "DIG-1" : "BAG-1",
                Quantity = 1,
                Amount = 10m,
                LineItemType = LineItemType.Product,
                ExtendedData = isDigital ? new Dictionary<string, object> { ["IsDigital"] = true } : []
            }
        ]
    };
}
