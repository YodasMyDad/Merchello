using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// "Black - S" alone does not tell staff which product it is, so every place names the product too.
/// </summary>
[Collection("Integration Tests")]
public class ProductNameWithVariantTests : IClassFixture<ServiceTestFixture>
{
    private const string Variant = "Black - S";
    private const string FullName = "Classic Backpack — Black - S";
    private readonly ServiceTestFixture _fixture;

    public ProductNameWithVariantTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(null, FullName)]
    [InlineData(Variant, FullName)] // As older subscriptions keep it
    [InlineData("Backpack Club", "Backpack Club")]
    public async Task Subscription_AndItsRenewalOrder(string? planName, string expected)
    {
        var (product, warehouse) = await CreateProductAsync(isSubscription: true);
        var customer = _fixture.CreateDataBuilder().CreateCustomer("club@example.com");
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var subscriptions = _fixture.GetService<ISubscriptionService>();
        var created = await subscriptions.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = planName,
            UnitAmount = 20m,
            Quantity = 1,
            WarehouseId = warehouse.Id
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(x => x.Message)));

        var detail = (await subscriptions.GetDetailByIdAsync(created.ResultObject!.Id)).ShouldNotBeNull();
        detail.PlanName.ShouldBe(expected);
        detail.ProductName.ShouldBe(FullName);
        (await subscriptions.GetByCustomerAsync(customer.Id)).ShouldHaveSingleItem().PlanName.ShouldBe(expected);

        var renewed = await subscriptions.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ResultObject.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_1",
            Amount = 20m,
            CurrencyCode = created.ResultObject.CurrencyCode,
            Quantity = 1
        }, transactionId: "tx_1");
        renewed.Success.ShouldBeTrue(string.Join("; ", renewed.Messages.Select(x => x.Message)));
        await using var db = _fixture.CreateDbContext();
        (await db.LineItems.AsNoTracking().SingleAsync(x => x.LineItemType == LineItemType.Product)).Name.ShouldBe(expected);
    }

    [Fact]
    public async Task ItemThatCanBeReturned()
    {
        var (product, warehouse) = await CreateProductAsync();
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 22m);
        (invoice.SubTotal, invoice.Tax) = (22m, 0m);
        data.CreatePayment(invoice, 22m);
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption(warehouse: warehouse), OrderStatus.Completed);
        order.ShippedDate = DateTime.UtcNow.AddDays(-3);
        data.CreateLineItem(order, product, amount: 20m).ExtendedData[Core.Constants.ExtendedDataKeys.ProductRootName] = "Classic Backpack";
        data.CreateLineItem(order, name: "Gift wrap", amount: 2m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var eligibility = await _fixture.GetService<IReturnService>().GetReturnEligibilityAsync(invoice.Id);

        eligibility.IneligibleReason.ShouldBeNull();
        eligibility.LineItems.Select(x => x.Name).ShouldBe([FullName, "Gift wrap"], ignoreOrder: true);
    }

    [Fact]
    public async Task StockMovement_WhichIsAlsoFoundByTheNameOfTheProduct()
    {
        var (product, warehouse) = await CreateProductAsync();
        (await _fixture.GetService<IInventoryService>().ReserveStockAsync(product.Id, warehouse.Id, 1)).Success.ShouldBeTrue();

        var page = await _fixture.GetService<IWarehouseService>().GetInventoryMovementsAsync(new InventoryMovementQueryParameters { Search = "backpack" });

        var movement = page.Items.ShouldHaveSingleItem();
        movement.ProductName.ShouldBe(FullName);
        movement.MovementTypeLabel.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ItemThatStaffAddToAnOrder()
    {
        var (product, _) = await CreateProductAsync();

        var line = LineItemFactory.CreateProductForOrderEdit(Guid.NewGuid(), product, quantity: 1, isTaxable: true, taxRate: 20m);

        line.Name.ShouldBe(FullName);
    }

    private async Task<(Product Product, Warehouse Warehouse)> CreateProductAsync(bool isSubscription = false)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        data.CreateShippingOption("Standard", warehouse);
        var root = data.CreateProductRoot("Classic Backpack");
        root.IsSubscriptionProduct = isSubscription;
        var product = data.CreateProduct(Variant, root, price: 20m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 10);
        await data.SaveChangesAsync();
        return (product, warehouse);
    }
}
