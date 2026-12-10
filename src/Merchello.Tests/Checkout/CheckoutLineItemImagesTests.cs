using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

public class CheckoutLineItemImagesTests
{
    [Fact]
    public async Task MapBasketToDtoWithCurrencyAsync_WhenExtendedDataHasNoImageUrl_ResolvesProductImage()
    {
        var productId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            CurrencySymbol = "£",
            SubTotal = 25m,
            Total = 25m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Sku = "TEE-BLK-M",
                    Name = "Classic Cotton Tee - Charcoal - M",
                    Quantity = 1,
                    Amount = 25m,
                    LineItemType = LineItemType.Product
                }
            ]
        };

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: false,
            TaxCountryCode: "GB",
            TaxRegionCode: null);

        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayContext);

        var productService = new Mock<IProductService>();
        productService
            .Setup(p => p.GetProductImagesAsync(
                It.Is<IEnumerable<Guid>>(ids => ids.Contains(productId)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, string?>
            {
                [productId] = "/media/sample/classic-cotton-tee.jpg"
            });

        var settings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" });
        var currencyService = new CurrencyService(settings);

        var mapper = new CheckoutDtoMapper(
            storefrontContext.Object,
            currencyService,
            settings,
            productService: productService.Object);

        var dto = await mapper.MapBasketToDtoWithCurrencyAsync(basket);

        dto.LineItems.Count.ShouldBe(1);
        dto.LineItems[0].ImageUrl.ShouldBe("/media/sample/classic-cotton-tee.jpg");
    }

    [Fact]
    public async Task OrderConfirmationService_WhenLineItemHasNoImageUrl_ResolvesCatalogMediaKey()
    {
        var invoiceId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var mediaKey = Guid.NewGuid();

        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-1001",
            CurrencyCode = "GBP",
            CurrencySymbol = "£",
            SubTotal = 25m,
            Total = 25m,
            BillingAddress = new Address { Name = "Ada Lovelace", Email = "ada@example.com", CountryCode = "GB" },
            ShippingAddress = new Address { Name = "Ada Lovelace", CountryCode = "GB" },
            Orders =
            [
                new Order
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = invoiceId,
                    ShippingCost = 0m,
                    LineItems =
                    [
                        new LineItem
                        {
                            Id = Guid.NewGuid(),
                            ProductId = productId,
                            Sku = "TEE-BLK-M",
                            Name = "Classic Cotton Tee",
                            Quantity = 1,
                            Amount = 25m,
                            LineItemType = LineItemType.Product
                        }
                    ]
                }
            ]
        };

        var invoiceService = new Mock<IInvoiceService>();
        invoiceService.Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var localityCatalog = new Mock<ILocalityCatalog>();
        localityCatalog.Setup(l => l.GetCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var productService = new Mock<IProductService>();
        productService
            .Setup(p => p.GetProductImagesAsync(
                It.Is<IEnumerable<Guid>>(ids => ids.Contains(productId)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, string?>
            {
                [productId] = mediaKey.ToString()
            });

        var mediaUrlResolver = new Mock<IMediaUrlResolver>();
        mediaUrlResolver.Setup(m => m.ResolveMediaUrl(mediaKey.ToString()))
            .Returns("/media/resolved/classic-cotton-tee.jpg");

        var settings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" });
        var currencyService = new CurrencyService(settings);

        var service = new OrderConfirmationService(
            invoiceService.Object,
            localityCatalog.Object,
            currencyService,
            settings,
            productService: productService.Object,
            mediaUrlResolver: mediaUrlResolver.Object);

        var confirmation = await service.GetOrderConfirmationAsync(invoiceId);

        confirmation.ShouldNotBeNull();
        confirmation.LineItems.Count.ShouldBe(1);
        confirmation.LineItems[0].ImageUrl.ShouldBe("/media/resolved/classic-cotton-tee.jpg");
    }
}
