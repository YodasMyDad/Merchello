using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Verifies that the database-level customer trade credit lock (<c>CustomerCreditDbLock</c>) prevents two servers
/// (bypassing in-process <c>CustomerCreditLocks</c> via <see cref="OtherServer"/>) from concurrently committing two
/// purchase-order baskets that together exceed the customer's credit limit.
/// </summary>
[Collection("Integration Tests")]
public class CustomerCreditMultiServerLockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task ConcurrentPurchaseOrdersAcrossTwoServers_OnDifferentBaskets_NeverExceedCreditLimit()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var shippingOption = data.CreateShippingOption("Free Post", warehouse, fixedCost: 0m);
        var taxGroup = data.CreateTaxGroup("Zero", 0m);
        var root = data.CreateProductRoot("Widget", taxGroup);
        var product = data.CreateProduct("Widget", root, 60m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        var customer = data.CreateCustomer(email: "trade@example.com");
        customer.HasAccountTerms = true;
        customer.PaymentTermsDays = 30;
        customer.CreditLimit = 100m; // Enough for ONE $60 basket, never TWO ($120)
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var (basketA, sessionA) = await BuildReadyBasketAsync(product, customer.Id, shippingOption.Id);
        var (basketB, sessionB) = await BuildReadyBasketAsync(product, customer.Id, shippingOption.Id);

        var checkoutInvoiceService = (ICheckoutInvoiceService)fixture.GetService<IInvoiceService>();

        // Run both commits concurrently via OtherServer (bypassing in-process CustomerCreditLocks completely)
        var taskA = OtherServer.RunAsync(() =>
            checkoutInvoiceService.CreateOrderFromBasketWithCreditLimitAsync(
                basketA,
                sessionA,
                customer.Id,
                purchaseOrder: "PO-NODE-A",
                suppressNotifications: true));

        var taskB = OtherServer.RunAsync(() =>
            checkoutInvoiceService.CreateOrderFromBasketWithCreditLimitAsync(
                basketB,
                sessionB,
                customer.Id,
                purchaseOrder: "PO-NODE-B",
                suppressNotifications: true));

        var results = await Task.WhenAll(taskA, taskB);

        results.Count(r => r.Success).ShouldBe(1);
        results.Count(r => !r.Success).ShouldBe(1);
        results.Single(r => !r.Success).Messages
            .ShouldContain(m => m.Message!.Contains("credit limit", StringComparison.OrdinalIgnoreCase));

        await using var db = fixture.CreateDbContext();
        var activeInvoices = await db.Invoices.AsNoTracking()
            .Where(i => i.CustomerId == customer.Id && !i.IsCancelled && !i.IsDeleted)
            .ToListAsync();
        activeInvoices.Count.ShouldBe(1);
        activeInvoices[0].Total.ShouldBeLessThanOrEqualTo(100m);
    }

    [Fact]
    public async Task SetPurchaseOrderWithCreditLimitAsync_BlocksWhenExistingDebtPlusInvoiceExceedsLimit()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var data = fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(email: "trade2@example.com");
        customer.HasAccountTerms = true;
        customer.PaymentTermsDays = 30;
        customer.CreditLimit = 100m;
        var existingInvoice = data.CreateInvoice(customer: customer, total: 70m);
        existingInvoice.PurchaseOrder = "PO-EXISTING";
        var newInvoice = data.CreateInvoice(customer: customer, total: 50m);
        newInvoice.BasketId = Guid.NewGuid();
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var checkoutInvoiceService = (ICheckoutInvoiceService)fixture.GetService<IInvoiceService>();
        var refused = await OtherServer.RunAsync(() =>
            checkoutInvoiceService.SetPurchaseOrderWithCreditLimitAsync(
                newInvoice.Id,
                "PO-OVER-LIMIT",
                customer.Id,
                newInvoice.BasketId));

        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldContain(m => m.Message!.Contains("credit limit", StringComparison.OrdinalIgnoreCase));

        await using var db = fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == newInvoice.Id)).PurchaseOrder.ShouldBeNull();
    }

    private async Task<(Basket Basket, CheckoutSession Session)> BuildReadyBasketAsync(
        Core.Products.Models.Product product,
        Guid customerId,
        Guid shippingOptionId)
    {
        var checkoutService = fixture.GetService<ICheckoutService>();
        var basket = checkoutService.CreateBasket(customerId: customerId);
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        Address CreateAddress() => new()
        {
            Name = "Trade Buyer",
            Email = "trade@example.com",
            AddressOne = "10 High St",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        };
        basket.BillingAddress = CreateAddress();
        basket.ShippingAddress = CreateAddress();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateAddress(),
            ShippingAddress = CreateAddress(),
            ShippingSameAsBilling = true
        };

        var groups = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = session
        });
        foreach (var group in groups.Groups)
        {
            session.SelectedShippingOptions[group.GroupId] = $"so:{shippingOptionId}";
        }

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB"
        });
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        return (basket, session);
    }
}
