using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A corrected street never costs anything, and a move that costs more is agreed to before it is saved.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionAddressChangeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionAddressChangeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Theory]
    [InlineData("disabled", true)]
    [InlineData("disabled", false)]
    [InlineData("deleted", true)]
    [InlineData("deleted", false)]
    [InlineData("warehouse", true)]
    [InlineData("warehouse", false)]
    [InlineData("supplier", true)]
    public async Task ACorrectedStreet_NeverChangesThePrice_WhenTheOptionIsGone(string whatIsGone, bool isReplaced)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await RemoveAsync(site, whatIsGone);
        if (isReplaced)
        {
            await AddOptionAsync(site, cost: 9m, inNewWarehouse: whatIsGone == "warehouse");
        }

        var result = await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address());

        await ShouldStayAsync(site, result, total: 14m);
        (await site.GetAllSubscriptionsAsync()).Single().ShippingAddress!.AddressOne.ShouldBe("2 New Street");
        var renewal = await site.RenewAsync(subscription, 14m);
        renewal.Total.ShouldBe(14m);
        renewal.Orders!.ShouldAllBe(o => o.ShippingCost == 4m && o.Status == OrderStatus.ReadyToFulfill);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task ACorrectedPostcode_InTheSameRegion_KeepsThePrice(string whatIsGone)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await RemoveAsync(site, whatIsGone);
        await AddOptionAsync(site, cost: 9m);
        var address = SubscriptionRenewalTestHost.Address();
        address.PostalCode = "ZZ9 9ZZ";

        await ShouldStayAsync(site, await site.MoveAsync(subscription, address), total: 14m);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task AMoveToADearerCountry_AsksFirst_AlsoWhenTheOptionIsGone(string whatIsGone)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await site.SetDeliveryCostAsync("FR", 7m);
        await RemoveAsync(site, whatIsGone);
        await AddOptionAsync(site, cost: 9m);

        ShouldAsk(await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR")), 14m, 19m);
    }

    [Fact]
    public async Task AMoveThatCostsMore_ChangesNothingUntilTheNewTotalIsAgreedTo()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await site.SetDeliveryCostAsync("FR", 9m);
        var france = SubscriptionRenewalTestHost.Address("FR");

        ShouldAsk(await site.MoveAsync(subscription, france), 14m, 19m);
        ShouldAsk(await site.MoveAsync(subscription, france, confirmedTotal: 14m), 14m, 19m);
        ShouldAsk(await site.MoveAsync(subscription, france, confirmedTotal: 25m), 14m, 19m);
        (await site.Subscriptions.UpdateShippingAddressAsync(subscription.Id, france)).Success.ShouldBeFalse();

        site.AmountUpdates.ShouldBeEmpty();
        var unchanged = (await site.GetAllSubscriptionsAsync()).Single();
        (unchanged.GetRenewalTotal(), unchanged.ShippingAddress!.CountryCode).ShouldBe((14m, "GB"));

        // The rate went up while the customer was reading
        await site.SetDeliveryCostAsync("FR", 11m);
        ShouldAsk(await site.MoveAsync(subscription, france, confirmedTotal: 19m), 14m, 21m);
        site.AmountUpdates.ShouldBeEmpty();

        var agreed = await site.MoveAsync(subscription, france, confirmedTotal: 21m);

        agreed.Success.ShouldBeTrue();
        agreed.RequiredConfirmation.ShouldBeNull();
        site.AmountUpdates.ShouldHaveSingleItem().RenewalTotal.ShouldBe(21m);
        (await site.GetAllSubscriptionsAsync()).Single().GetRenewalTotal().ShouldBe(21m);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public async Task AMoveThatDoesNotCostMore_NeedsNoExtraStep(int newCost)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await site.SetDeliveryCostAsync("FR", newCost);

        var result = await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"));

        result.Success.ShouldBeTrue();
        (await site.GetAllSubscriptionsAsync()).Single().GetRenewalTotal().ShouldBe(10m + newCost);
    }

    // It cannot be done at all, so nobody is asked to agree to it first
    [Fact]
    public async Task AMoveTheProviderCannotBill_IsRefusedWithoutAQuestion()
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            Capabilities = new() { SupportsSubscriptions = true, SupportsQuantityChange = true }
        };
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await site.SetDeliveryCostAsync("FR", 9m);

        var result = await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"));

        result.Success.ShouldBeFalse();
        result.RequiredConfirmation.ShouldBeNull();
        (await site.GetAllSubscriptionsAsync()).Single().GetRenewalTotal().ShouldBe(14m);
    }

    // Staff invoice these themselves. The delivery cost of one from before the upgrade is part of what they charge.
    [Fact]
    public async Task AnOldManualSubscription_AsksToo_ButCodeThatCannotAnswerKeepsWorking()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await using (var db = _fixture.CreateDbContext())
        {
            var old = await db.Subscriptions.SingleAsync();
            old.PaymentProviderAlias = Constants.PaymentProviders.Aliases.Manual;
            old.ExtendedData = old.ExtendedData
                .Where(d => d.Key != Constants.ExtendedDataKeys.SubscriptionRenewalShipping)
                .ToDictionary(d => d.Key, d => d.Value);
            old.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost] = 4m;
            await db.SaveChangesAsync();
        }

        await site.SetDeliveryCostAsync("FR", 9m);

        ShouldAsk(await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR")), 14m, 19m);
        (await site.Subscriptions.UpdateShippingAddressAsync(subscription.Id, SubscriptionRenewalTestHost.Address("FR"))).Success.ShouldBeTrue();
        (await site.GetAllSubscriptionsAsync()).Single().GetRenewalTotal().ShouldBe(19m);
    }

    [Fact]
    public async Task ANewQuantity_IsPricedWithTheOptionThatWasSold_AlsoWhenItIsNoLongerOffered()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await RemoveAsync(site, "disabled");
        await AddOptionAsync(site, cost: 9m);

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();

        site.AmountUpdates.ShouldHaveSingleItem().RenewalTotal.ShouldBe(34m);
    }

    // Sold by 2.14.2: no terms, and the delivery cost was only there to look at
    [Fact]
    public async Task ASubscriptionFromBeforeTheUpgrade_KeepsItsPrice()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await using (var db = _fixture.CreateDbContext())
        {
            var old = await db.Subscriptions.SingleAsync();
            old.ExtendedData = old.ExtendedData
                .Where(d => d.Key is not (Constants.ExtendedDataKeys.SubscriptionRenewalShipping or Constants.ExtendedDataKeys.LinePricesIncludeTax))
                .ToDictionary(d => d.Key, d => d.Value);
            old.ExtendedData[Constants.ExtendedDataKeys.SubscriptionShippingCost] = 4m;
            await db.SaveChangesAsync();
        }

        await site.SetDeliveryCostAsync("FR", 9m);

        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"))).Success.ShouldBeTrue();
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 2)).Success.ShouldBeTrue();

        site.AmountUpdates.ShouldBeEmpty();
        site.QuantityUpdates.ShouldBe([2]);
        var shown = (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!;
        (shown.RenewalTotal, shown.EstimatedShippingCost).ShouldBe((20m, (decimal?)null));
        (await site.RenewAsync(subscription, 20m, quantity: 2)).Total.ShouldBe(20m);
    }

    // An implementation from before this question only has the method without an answer
    [Fact]
    public async Task AnotherImplementation_IsStillAskedToChangeTheAddress()
    {
        var updated = new CrudResult<Subscription>();
        updated.AddErrorMessage("Refused.");
        var service = new Mock<ISubscriptionService> { CallBase = true };
        service
            .Setup(s => s.UpdateShippingAddressAsync(It.IsAny<Guid>(), It.IsAny<Address>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updated);

        var result = await service.Object.UpdateShippingAddressAsync(
            new UpdateSubscriptionShippingAddressParameters { SubscriptionId = Guid.NewGuid(), ShippingAddress = SubscriptionRenewalTestHost.Address() });

        result.Success.ShouldBeFalse();
        result.RequiredConfirmation.ShouldBeNull();
    }

    private static void ShouldAsk(SubscriptionRenewalChangeResult result, decimal currentTotal, decimal newTotal)
    {
        result.Success.ShouldBeFalse();
        var asked = result.RequiredConfirmation.ShouldNotBeNull();
        (asked.CurrentRenewalTotal, asked.NewRenewalTotal, asked.CurrencyCode).ShouldBe((currentTotal, newTotal, "GBP"));
        asked.Error.ShouldContain(asked.FormattedNewRenewalTotal);
        asked.FormattedNewRenewalTotal.ShouldContain(newTotal.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task ShouldStayAsync(SubscriptionRenewalTestHost site, SubscriptionRenewalChangeResult result, decimal total)
    {
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        site.AmountUpdates.ShouldBeEmpty();
        (await site.GetAllSubscriptionsAsync()).Single().GetRenewalTotal().ShouldBe(total);
    }

    private async Task RemoveAsync(SubscriptionRenewalTestHost site, string what)
    {
        await using var db = _fixture.CreateDbContext();
        switch (what)
        {
            case "disabled":
                (await db.ShippingOptions.SingleAsync(o => o.Id == site.Delivery.Id)).IsEnabled = false;
                break;
            case "deleted":
                db.ShippingOptions.Remove(await db.ShippingOptions.SingleAsync(o => o.Id == site.Delivery.Id));
                break;
            case "supplier":
                await db.ShippingOptions.Where(o => o.Id == site.Delivery.Id).ExecuteDeleteAsync();
                await db.Suppliers.ExecuteDeleteAsync();
                break;
            default:
                // As a merchant can: the orders that used the warehouse keep its ID
                await db.ProductWarehouses.Where(w => w.WarehouseId == site.Warehouse.Id).ExecuteDeleteAsync();
                await db.ProductRootWarehouses.Where(w => w.WarehouseId == site.Warehouse.Id).ExecuteDeleteAsync();
                await db.ShippingOptions.Where(o => o.WarehouseId == site.Warehouse.Id).ExecuteDeleteAsync();
                await db.Warehouses.Where(w => w.Id == site.Warehouse.Id).ExecuteDeleteAsync();
                break;
        }

        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AddOptionAsync(SubscriptionRenewalTestHost site, decimal cost, bool inNewWarehouse = false)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = inNewWarehouse ? data.CreateWarehouse("New", "GB") : await _fixture.DbContext.Warehouses.SingleAsync();
        if (inNewWarehouse)
        {
            data.AddServiceRegion(warehouse, "GB");
            data.AddWarehouseToProductRoot(await _fixture.DbContext.RootProducts.SingleAsync(), warehouse);
        }

        data.CreateShippingOption("New standard", warehouse, fixedCost: cost);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
