using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Subscriptions.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// Staff see what a store still has to finish before they archive it.
/// </summary>
[Collection("Integration Tests")]
public class StoreOpenBusinessTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task OpenOrdersAndSubscriptions_AreCountedForTheStoreOnly()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var stores = fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var store = await CreateStoreAsync(stores, "uk");
        var other = await CreateStoreAsync(stores, "fr");
        fixture.DbContext.ChangeTracker.Clear();
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Warehouse", "GB");

        void AddInvoice(MerchelloStore owner, bool isCancelled, params OrderStatus[] statuses)
        {
            var invoice = builder.CreateInvoice(total: 10m);
            invoice.StoreId = owner.Id;
            invoice.IsCancelled = isCancelled;
            foreach (var status in statuses)
            {
                builder.CreateOrder(invoice, warehouse, status: status).StoreId = owner.Id;
            }
        }

        AddInvoice(store, false, OrderStatus.Processing, OrderStatus.OnHold); // One order for the customer, in two parts
        AddInvoice(store, false, OrderStatus.Shipped, OrderStatus.PartiallyShipped);
        AddInvoice(store, false, OrderStatus.FulfilmentFailed);
        AddInvoice(store, false, OrderStatus.Shipped, OrderStatus.Cancelled);
        AddInvoice(store, false, OrderStatus.Completed);
        AddInvoice(store, true, OrderStatus.Pending);
        AddInvoice(other, false, OrderStatus.Pending);
        var root = builder.CreateProductRoot("Box", builder.CreateTaxGroup("Standard", 0m), builder.CreateProductType("Sub", "sub"));
        var product = builder.CreateProduct("SUB", root, 25m);
        var customer = builder.CreateCustomer("subscriber@example.com");
        foreach (var status in Enum.GetValues<SubscriptionStatus>())
        {
            fixture.DbContext.Subscriptions.Add(new Subscription
            {
                Id = Guid.NewGuid(),
                StoreId = store.Id,
                CustomerId = customer.Id,
                ProductId = product.Id,
                PaymentProviderAlias = "stripe",
                ProviderSubscriptionId = $"sub_{status}",
                PlanName = "Box",
                Status = status,
                CurrencyCode = "GBP"
            });
        }

        await builder.SaveChangesAsync();

        var business = await stores.GetOpenBusinessAsync(store.Id);

        business.OpenOrderCount.ShouldBe(3);
        business.ActiveSubscriptionCount.ShouldBe(5, "all but the cancelled and the ended one");
        (await stores.GetOpenBusinessAsync(other.Id)).OpenOrderCount.ShouldBe(1);
    }

    private static async Task<MerchelloStore> CreateStoreAsync(IMerchelloMultiStoreService stores, string key) =>
        (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = key, DisplayName = key })).ResultObject!;
}
