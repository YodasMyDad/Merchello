using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A bundle of two mugs and an e-book. The e-book has no stock record and needs none: only the mugs are reserved, sent and
/// given back.
/// </summary>
[Collection("Integration Tests")]
public class BundleWithDigitalPartTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BundleWithDigitalPartTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Order_ReservesOnlyThePhysicalPart_AndCancellingFreesIt()
    {
        var order = await OrderAsync(units: 2);
        await AssertMugsAsync(stock: 10, reserved: 4);

        await Invoices.CancelOrderAsync(order.Id, "test");

        await AssertMugsAsync(stock: 10, reserved: 0);
    }

    [Fact]
    public async Task Order_CalledShipped_TakesOnlyThePhysicalPart()
    {
        var order = await OrderAsync(units: 2);

        var result = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.Processing });
        result.ResultObject.ShouldBeTrue();
        result = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.Shipped });

        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await AssertMugsAsync(stock: 6, reserved: 0);
    }

    [Fact]
    public async Task FulfilmentProvider_IsAskedForOnlyThePhysicalPart()
    {
        var order = await OrderAsync(units: 2);
        var builder = _fixture.CreateDataBuilder();
        var configuration = builder.CreateFulfilmentProviderConfiguration("test-3pl", "Test 3PL");
        await builder.SaveChangesAsync();
        await _fixture.DbContext.Warehouses.ExecuteUpdateAsync(set => set.SetProperty(w => w.FulfilmentProviderConfigurationId, configuration.Id));
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(set => set.SetProperty(o => o.Status, OrderStatus.ReadyToFulfill));
        _fixture.DbContext.ChangeTracker.Clear();

        FulfilmentOrderRequest? sent = null;
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "test-3pl", DisplayName = "Test 3PL", SupportsOrderSubmission = true });
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Callback((FulfilmentOrderRequest request, CancellationToken _) => sent = request)
            .ReturnsAsync(FulfilmentOrderResult.Succeeded("REF-1"));
        var registered = new RegisteredFulfilmentProvider(provider.Object, configuration);
        var providers = new Mock<IFulfilmentProviderManager>();
        providers.Setup(m => m.GetConfiguredProviderAsync(configuration.Id, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        providers.Setup(m => m.GetProviderAsync("test-3pl", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);

        var result = await ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, providers.Object).SubmitOrderAsync(order.Id);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        var line = sent.ShouldNotBeNull().LineItems.ShouldHaveSingleItem();
        (line.Sku, line.Quantity).ShouldBe(("MUG", 4));
    }

    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();

    private async Task<Order> OrderAsync(int units)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB" }]);
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var tax = builder.CreateTaxGroup("Standard", 20m);
        var mug = builder.CreateProduct("Mug", builder.CreateProductRoot("Mug", tax), price: 10m);
        mug.Sku = "MUG";
        builder.CreateProductWarehouse(mug, warehouse, stock: 10, trackStock: true);
        var book = builder.CreateProductRoot("E-book", tax);
        book.IsDigitalProduct = true;
        var bookProduct = builder.CreateProduct("E-book", book, price: 10m);
        bookProduct.Sku = "BOOK";
        var set = builder.CreateProductRoot("Set", tax);
        builder.AddWarehouseToProductRoot(set, warehouse);
        var bundle = builder.CreateProduct("Set", set, price: 30m);
        bundle.Sku = "SET";
        await builder.SaveChangesAsync();
        await new BundleTestCatalog(_fixture).SaveBundleAsync(bundle, (mug, 2), (bookProduct, 1));
        _fixture.DbContext.ChangeTracker.Clear();

        var product = await _fixture.DbContext.Products.Include(p => p.ProductRoot).AsNoTracking().SingleAsync(p => p.Id == bundle.Id);
        product.BundleFulfilmentMode.ShouldBe(BundleFulfilmentMode.ExplodeComponents);
        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("GBP");
        basket.BillingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB");
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, units), "GB");
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var started = await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = "john@example.com"
        });
        started.Success.ShouldBeTrue(string.Join("; ", started.Messages.Select(message => message.Message)));
        var group = started.ResultObject!.GroupingResult.Groups.ShouldHaveSingleItem();
        var result = await Invoices.CreateOrderFromBasketAsync(started.ResultObject.Basket, new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = group.AvailableShippingOptions.First().SelectionKey }
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(message => message.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!.Orders!.Single();
    }

    private async Task AssertMugsAsync(int stock, int reserved)
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.Product.Sku == "MUG");
        (row.Stock, row.ReservedStock).ShouldBe((stock, reserved));
    }
}
