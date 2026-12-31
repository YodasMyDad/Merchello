using Merchello.Core;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.BackInStock;

/// <summary>
/// The email says the price that the shop shows.
/// </summary>
[Collection("Integration Tests")]
public class BackInStockPriceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, 30)]
    [InlineData(false, false, 25)]
    [InlineData(false, true, 25)]
    public async Task Price_IsShownAsInTheShop(bool showsTax, bool isGross, int price)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var before = (settings.DisplayPricesIncTax, settings.PricesIncludeTax);
        (settings.DisplayPricesIncTax, settings.PricesIncludeTax) = (showsTax, isGross);
        try
        {
            var builder = fixture.CreateDataBuilder();
            var warehouse = builder.CreateWarehouse("Main", "US");
            builder.AddServiceRegion(warehouse, "US");
            var root = builder.CreateProductRoot("Mug", builder.CreateTaxGroup("VAT", 20m));
            var product = builder.CreateProduct("Mug", root, 25m);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var stock = builder.CreateProductWarehouse(product, warehouse, stock: 0, trackStock: true);
            await builder.SaveChangesAsync();
            List<BackInStockNotification> sent = [];
            var publisher = new Mock<IMerchelloNotificationPublisher>();
            publisher.Setup(x => x.PublishAsync(It.IsAny<BackInStockNotification>(), It.IsAny<CancellationToken>()))
                .Callback<BackInStockNotification, CancellationToken>((n, _) => sent.Add(n))
                .Returns(Task.CompletedTask);
            var waitlist = ActivatorUtilities.CreateInstance<BackInStockService>(fixture.ServiceProvider, publisher.Object);
            (await waitlist.SubscribeAsync(new SubscribeBackInStockParameters { ProductId = product.Id, Email = "shopper@example.com" })).Success.ShouldBeTrue();
            stock.Stock = 3;
            await fixture.DbContext.SaveChangesAsync();

            await waitlist.ProcessRestockNotificationsAsync();

            sent.ShouldHaveSingleItem().FormattedPrice.ShouldBe(
                fixture.GetService<ICurrencyService>().FormatAmount(price, settings.StoreCurrencyCode));
        }
        finally
        {
            (settings.DisplayPricesIncTax, settings.PricesIncludeTax) = before;
        }
    }
}
