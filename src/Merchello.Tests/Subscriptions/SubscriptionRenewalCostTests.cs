using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// What a renewed product cost the store, for profit reports.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionRenewalCostTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionRenewalCostTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewal_CostOfGoodsIsInTheCurrencyOfTheStore(bool isForeign)
    {
        var storeCurrency = _fixture.GetService<IOptions<MerchelloSettings>>().Value.StoreCurrencyCode;
        var currency = isForeign ? "EUR" : storeCurrency;
        _fixture.SetExchangeRate("EUR", storeCurrency, 0.8547m);
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        data.CreateShippingOption("Standard", warehouse);
        var root = data.CreateProductRoot("Plan");
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Plan", root, price: 200m);
        product.CostOfGoods = 100m;
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 100);
        var customer = data.CreateCustomer("renewal@example.com");
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var subscriptions = _fixture.GetService<ISubscriptionService>();
        var created = await subscriptions.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id, ProductId = product.Id, PaymentProviderAlias = "manual", PlanName = "Plan",
            UnitAmount = 230m, CurrencyCode = currency, Quantity = 1, WarehouseId = warehouse.Id
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));

        var renewed = await subscriptions.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ResultObject!.ProviderSubscriptionId, ProviderInvoiceId = "inv_1", Amount = 230m, CurrencyCode = currency, Quantity = 1
        }, transactionId: "tx_1");

        renewed.Success.ShouldBeTrue(string.Join("; ", renewed.Messages.Select(x => x.Message)));
        await using var db = _fixture.CreateDbContext();
        var line = await db.LineItems.AsNoTracking().SingleAsync(x => x.LineItemType == LineItemType.Product);
        line.Cost.ShouldBe(isForeign ? 117m : 100m);
        (line.CostInStoreCurrency ?? line.Cost).ShouldBe(100m);
    }
}
