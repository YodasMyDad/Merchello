using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The provider bills a renewal before the customer changes the subscription, and reports it afterwards. The order holds
/// what was paid for, and staff look at it first when that is not clear.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionLateRenewalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionLateRenewalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Theory]
    [InlineData(1, 3, 14)]
    [InlineData(3, 1, 34)]
    public async Task ALateRenewal_SendsTheQuantityThatWasPaid(int paidQuantity, int newQuantity, int paid)
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, paidQuantity);
        await SetQuantityAsync(site, subscription, newQuantity);

        ShouldSend(await site.RenewAsync(subscription, paid, quantity: 1), paidQuantity, paid);
        ShouldSend(await site.RenewAsync(subscription, (newQuantity * 10m) + 4m, quantity: 1), newQuantity, (newQuantity * 10m) + 4m);

        (await site.GetAllSubscriptionsAsync()).Single().Quantity.ShouldBe(newQuantity);
    }

    [Fact]
    public async Task ALateRenewal_AfterTwoChanges_StillFindsWhatWasPaid()
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 3);
        await SetQuantityAsync(site, subscription, 2);

        ShouldSend(await site.RenewAsync(subscription, 14m), 1, 14m);
        ShouldSend(await site.RenewAsync(subscription, 34m), 3, 34m);
        ShouldSend(await site.RenewAsync(subscription, 24m), 2, 24m);
    }

    [Fact]
    public async Task ALateRenewal_ThatArrivesTwice_MakesOneOrder()
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 3);

        var first = await site.RenewAsync(subscription, 14m, providerInvoiceId: "in_late");
        var second = await site.RenewAsync(subscription, 14m, providerInvoiceId: "in_late");

        second.Id.ShouldBe(first.Id);
        ShouldSend(second, 1, 14m);
        await using var db = _fixture.CreateDbContext();
        (await db.SubscriptionInvoices.CountAsync()).ShouldBe(2); // The first order and one renewal
    }

    [Fact]
    public async Task ALateRenewal_FromBeforeAMove_IsHeldWithTheAddressThatWasPaidFor()
    {
        var site = CreateSite(_fixture.GetService<IInventoryService>());
        var subscription = await SubscribeAsync(site, quantity: 2);
        await site.SetDeliveryCostAsync("FR", 9m);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"), confirmedTotal: 29m)).Success.ShouldBeTrue();
        var reserved = await ReadReservedAsync();

        var late = await site.RenewAsync(subscription, 24m);

        ShouldHold(late, "address");
        late.ShippingAddress.CountryCode.ShouldBe("GB");
        late.Orders!.Single().ShippingCost.ShouldBe(4m);
        (await ReadReservedAsync()).ShouldBe(reserved);

        var next = await site.RenewAsync(subscription, 29m);
        ShouldSend(next, 2, 29m);
        next.ShippingAddress.CountryCode.ShouldBe("FR");
    }

    [Fact]
    public async Task AHeldLateRenewal_ReservesItsStockWhenStaffReleaseIt()
    {
        var site = CreateSite(_fixture.GetService<IInventoryService>());
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 2);
        var order = (await site.RenewAsync(subscription, 17m)).Orders!.Single();
        var reserved = await ReadReservedAsync();

        var released = await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.ReadyToFulfill });

        released.Success.ShouldBeTrue(string.Join("; ", released.Messages.Select(m => m.Message)));
        (await ReadReservedAsync()).ShouldBe(reserved + 2);
    }

    // Only the price says what was paid for. A street that was corrected as well changes nothing about that.
    [Fact]
    public async Task ALateRenewal_WithACorrectedStreet_GoesToTheCorrectedStreet()
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 3);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("GB", "3 Right Street"))).Success.ShouldBeTrue();
        var late = await site.RenewAsync(subscription, 14m);

        ShouldSend(late, 1, 14m);
        late.ShippingAddress.AddressOne.ShouldBe("3 Right Street");
    }

    [Fact]
    public async Task ARenewalThatFitsTwoQuantities_IsHeld()
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await site.SetDeliveryCostAsync("FR", 14m);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"), confirmedTotal: 24m)).Success.ShouldBeTrue();
        await SetQuantityAsync(site, subscription, 2);
        await site.SetDeliveryCostAsync("GB", 4m);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address())).Success.ShouldBeTrue(); // 2 x 10.00 and 4.00

        ShouldHold(await site.RenewAsync(subscription, 24m), "2 and of 1");
    }

    // Without a change there is only one quantity it can be for: see SubscriptionDiscountedRenewalTests
    [Fact]
    public async Task ARenewalThatFitsNothing_AfterAChange_IsHeld()
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 3);

        var renewal = await site.RenewAsync(subscription, 17m);

        renewal.Total.ShouldBe(17m);
        ShouldHold(renewal, "17.00 GBP");
    }

    [Theory]
    [InlineData(-10, true)]
    [InlineData(10, false)]
    public async Task ARenewalWithoutAnAmount_IsHeldOnlyWhenItCanBeFromBeforeTheChange(int periodStartsInDays, bool isHeld)
    {
        var site = CreateSite();
        var subscription = await SubscribeAsync(site, quantity: 1);
        await SetQuantityAsync(site, subscription, 3);
        await using (var db = _fixture.CreateDbContext())
        {
            // Ten days ahead stands for a change that was made ten days before the renewal
            var saved = await db.Subscriptions.SingleAsync();
            if (periodStartsInDays > 0)
            {
                var data = new Dictionary<string, object>(saved.ExtendedData);
                data["SubscriptionReplacedRenewalTerms"] = data["SubscriptionReplacedRenewalTerms"].ToString()!
                    .Replace(DateTime.UtcNow.ToString("yyyy-MM-dd"), DateTime.UtcNow.AddDays(-periodStartsInDays).ToString("yyyy-MM-dd"));
                saved.ExtendedData = data;
                await db.SaveChangesAsync();
            }
        }

        var renewal = await site.RenewAsync(
            subscription, amount: null, periodStart: DateTime.UtcNow.AddDays(Math.Min(0, periodStartsInDays)));

        if (isHeld)
        {
            ShouldHold(renewal, "did not report");
        }
        else
        {
            ShouldSend(renewal, 3, 34m);
        }
    }

    // PayPal and Braintree do not report a quantity. Without delivery in the price only the amount tells it.
    [Theory]
    [InlineData(1, 3, null)]
    [InlineData(3, 1, null)]
    [InlineData(1, 3, 1)]
    public async Task ALateRenewal_WithFreeDelivery_SendsTheQuantityThatWasPaid(int paidQuantity, int newQuantity, int? reportedQuantity)
    {
        var site = CreateSite();
        var subscription = await site.SubscribeAsync(
            await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, quantity: paidQuantity, hasFreeRenewalShipping: true));
        await SetQuantityAsync(site, subscription, newQuantity);

        ShouldSend(await site.RenewAsync(subscription, paidQuantity * 10m, reportedQuantity), paidQuantity, paidQuantity * 10m);

        (await site.GetAllSubscriptionsAsync()).Single().Quantity.ShouldBe(newQuantity);
    }

    // The price of such a subscription is managed at the provider, so another amount is no reason to stop its orders
    [Fact]
    public async Task ARenewalAtTheProvidersOwnPrice_IsNotHeld()
    {
        var site = CreateSite();
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, stripePriceId: "price_1"));

        ShouldSend(await site.RenewAsync(subscription, 12.5m), 1, 12.5m);
    }

    [Theory]
    [InlineData(14, 1)]
    [InlineData(34, 3)]
    public async Task ARenewal_AfterAChangeWithoutAnswer_SendsWhatWasPaid(int paid, int quantity)
    {
        var site = CreateSite();
        site.OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.");
        var subscription = await SubscribeAsync(site, quantity: 1);
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();

        ShouldSend(await site.RenewAsync(subscription, paid), quantity, paid);
        ShouldSend(await site.RenewAsync(subscription, paid), quantity, paid);
    }

    // PayPal bills forints in whole units
    [Fact]
    public async Task ARenewalInWholeUnits_IsRecognised()
    {
        var site = CreateSite();
        _fixture.SetExchangeRate("HUF", "GBP", 0.002m);
        var subscription = await site.SubscribeAsync(
            await site.CreateOrderAsync(price: 2499.60m, deliveryCost: 4m, currency: "HUF", pricingExchangeRate: 0.002m, total: 4499.60m));
        await SetQuantityAsync(site, subscription, 2);

        ShouldSend(await site.RenewAsync(subscription, 4500m), 1, 4500m);
        ShouldSend(await site.RenewAsync(subscription, 6999m), 2, 6999m);
    }

    private SubscriptionRenewalTestHost CreateSite(IInventoryService? inventoryService = null) =>
        new(_fixture, inventoryService: inventoryService);

    private static async Task<Subscription> SubscribeAsync(SubscriptionRenewalTestHost site, int quantity) =>
        await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, quantity: quantity));

    private static async Task SetQuantityAsync(SubscriptionRenewalTestHost site, Subscription subscription, int quantity) =>
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, quantity)).Success.ShouldBeTrue();

    private static void ShouldSend(Invoice renewal, int quantity, decimal total)
    {
        var order = renewal.Orders!.Single();
        (renewal.Total, order.LineItems!.Single().Quantity, order.Status).ShouldBe((total, quantity, OrderStatus.ReadyToFulfill));
        order.LineItems!.Single().Amount.ShouldBe((total - order.ShippingCost) / quantity);
    }

    private static void ShouldHold(Invoice renewal, string reason)
    {
        var order = renewal.Orders!.Single();
        var line = order.LineItems!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNull().ShouldContain(reason);
        UnreservedStock.Get(order).ShouldBe(new Dictionary<Guid, int> { [line.Id] = line.Quantity });
    }

    private async Task<int> ReadReservedAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.SumAsync(pw => pw.ReservedStock);
    }
}
