using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

/// <summary>
/// An order from before stores existed has no store. It belongs to the default store, and so do its discounts.
/// </summary>
[Collection("Integration Tests")]
public class OrderWithoutStoreDiscountTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, true)] // the default store's discount, working in that store
    [InlineData(true, true, true)] // the same, working in all stores
    [InlineData(null, false, true)] // a discount of no store
    [InlineData(false, false, false)] // another store's discount
    [InlineData(false, true, false)]
    public async Task Discount_AppliesWhenItBelongsToTheDefaultStore(bool? isDefaultStoreDiscount, bool allStores, bool expected)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var defaultStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", DisplayName = "Default", IsDefault = true, IsActive = true };
        var otherStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "other", DisplayName = "Other", IsActive = true };
        fixture.DbContext.MerchelloStores.AddRange(defaultStore, otherStore);
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var invoice = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Free", warehouse, 0m), OrderStatus.Pending);
        builder.CreateLineItem(order, name: "Item", quantity: 1, amount: 100m, isTaxable: false, taxRate: 0m);
        var discount = new Discount
        {
            StoreId = isDefaultStoreDiscount switch { true => defaultStore.Id, false => otherStore.Id, _ => null },
            Name = "Fifteen off", Status = DiscountStatus.Active, Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code, Code = "FIFTEEN", ValueType = DiscountValueType.FixedAmount, Value = 15m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        fixture.DbContext.Discounts.Add(discount);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        invoice.StoreId.ShouldBeNull();

        var storeContext = fixture.GetService<IStoreContext>();
        using var scope = allStores
            ? storeContext.BeginAllStoresScope()
            : storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true);
        var result = await fixture.GetService<IInvoiceService>().ApplyPromotionalDiscountAsync(
            new ApplyPromotionalDiscountParameters { InvoiceId = invoice.Id, DiscountId = discount.Id, AuthorName = "Admin" });

        result.Success.ShouldBe(expected, string.Join("; ", result.Messages.Select(m => m.Message)));
        if (expected)
        {
            result.ResultObject!.Total.ShouldBe(85m);
        }
    }
}
