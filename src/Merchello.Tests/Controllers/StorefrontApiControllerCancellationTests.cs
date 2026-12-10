using Merchello.Controllers;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

[Collection("Integration Tests")]
public class StorefrontApiControllerCancellationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProductService _productService;
    private readonly ICurrencyService _currencyService;
    private readonly IStorefrontDtoMapper _storefrontDtoMapper;
    private readonly IOptions<MerchelloSettings> _settings;

    public StorefrontApiControllerCancellationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _productService = fixture.GetService<IProductService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _storefrontDtoMapper = new StorefrontDtoMapper(
            _currencyService,
            fixture.GetService<ICurrencyConversionService>());
        _settings = fixture.GetService<IOptions<MerchelloSettings>>();
    }

    [Fact]
    public async Task UpdateQuantity_WhenBasketItemQuantityChangingCancelled_ReturnsBadRequestWithCancelReason()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemQuantityChangingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemQuantityChangingNotification, CancellationToken>((n, _) => n.CancelOperation("Limit 1 per order"))
            .ReturnsAsync(true);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await SeedTestProductAsync();

        var basket = checkoutService.CreateBasket("USD");
        var lineItem = checkoutService.CreateLineItem(product, 1)!;
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.GetService<ICheckoutSessionService>().CacheBasket(basket);

        var controller = CreateController(checkoutService);

        var result = await controller.UpdateQuantity(new UpdateQuantityDto
        {
            LineItemId = lineItem.Id,
            Quantity = 5
        }, CancellationToken.None);

        var badRequest = result.ShouldBeOfType<BadRequestObjectResult>();
        var dto = badRequest.Value.ShouldBeOfType<BasketOperationResultDto>();
        dto.Success.ShouldBeFalse();
        dto.Message.ShouldBe("Limit 1 per order");
        dto.ItemCount.ShouldBe(1);
    }

    [Fact]
    public async Task UpdateQuantityZero_WhenBasketItemRemovingCancelled_ReturnsBadRequestWithCancelReason()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemRemovingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemRemovingNotification, CancellationToken>((n, _) => n.CancelOperation("Bundle base item cannot be removed"))
            .ReturnsAsync(true);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await SeedTestProductAsync();

        var basket = checkoutService.CreateBasket("USD");
        var lineItem = checkoutService.CreateLineItem(product, 2)!;
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.GetService<ICheckoutSessionService>().CacheBasket(basket);

        var controller = CreateController(checkoutService);

        var result = await controller.UpdateQuantity(new UpdateQuantityDto
        {
            LineItemId = lineItem.Id,
            Quantity = 0
        }, CancellationToken.None);

        var badRequest = result.ShouldBeOfType<BadRequestObjectResult>();
        var dto = badRequest.Value.ShouldBeOfType<BasketOperationResultDto>();
        dto.Success.ShouldBeFalse();
        dto.Message.ShouldBe("Bundle base item cannot be removed");
        dto.ItemCount.ShouldBe(2);
    }

    [Fact]
    public async Task RemoveItem_WhenBasketItemRemovingCancelled_ReturnsBadRequestWithCancelReason()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemRemovingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemRemovingNotification, CancellationToken>((n, _) => n.CancelOperation("Required item cannot be removed"))
            .ReturnsAsync(true);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await SeedTestProductAsync();

        var basket = checkoutService.CreateBasket("USD");
        var lineItem = checkoutService.CreateLineItem(product, 1)!;
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.GetService<ICheckoutSessionService>().CacheBasket(basket);

        var controller = CreateController(checkoutService);

        var result = await controller.RemoveItem(lineItem.Id, CancellationToken.None);

        var badRequest = result.ShouldBeOfType<BadRequestObjectResult>();
        var dto = badRequest.Value.ShouldBeOfType<BasketOperationResultDto>();
        dto.Success.ShouldBeFalse();
        dto.Message.ShouldBe("Required item cannot be removed");
        dto.ItemCount.ShouldBe(1);
    }

    private StorefrontApiController CreateController(ICheckoutService checkoutService)
    {
        var storefrontContext = new Mock<IStorefrontContextService>();
        storefrontContext
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: "USD",
                CurrencySymbol: "$",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: "USD",
                DisplayPricesIncTax: false,
                TaxCountryCode: "US",
                TaxRegionCode: null));

        var controller = new StorefrontApiController(
            checkoutService,
            Mock.Of<ICheckoutDiscountService>(),
            storefrontContext.Object,
            _productService,
            Mock.Of<ILocationsService>(),
            _currencyService,
            _storefrontDtoMapper,
            _settings);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = _fixture.MockHttpContext.HttpContext!
        };

        return controller;
    }

    private async Task<Product> SeedTestProductAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("General", "general");
        var root = builder.CreateProductRoot("Test Widget", taxGroup, productType);
        var product = builder.CreateProduct("Test Widget", root, 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        await builder.SaveChangesAsync();
        return product;
    }
}
