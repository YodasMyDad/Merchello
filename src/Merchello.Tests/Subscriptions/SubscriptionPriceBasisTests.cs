using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Whether a subscription's price includes tax is decided when it is sold. The store's setting of today says nothing about it.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionPriceBasisTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionPriceBasisTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));
    }

    /// <summary>
    /// A price with tax stays the same abroad. A price without tax gets the new country's tax, which the provider cannot bill.
    /// </summary>
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)] // Sold before the subscription kept its own record
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task AnotherCountry_FollowsThePriceListOfTheSale(bool storePricesIncludeTax, bool linePricesIncludeTax, bool isFromBefore)
    {
        var site = new SubscriptionRenewalTestHost(_fixture, new MerchelloSettings { PricesIncludeTax = storePricesIncludeTax });
        var invoice = await site.CreateOrderAsync(price: 12m, deliveryCost: 0m, taxRate: 20m, linePricesIncludeTax: linePricesIncludeTax);
        await SetFrenchTaxAsync(10m);
        var subscription = await site.SubscribeAsync(invoice);
        if (isFromBefore)
        {
            await ForgetTheRecordAsync(subscription.Id);
        }

        var result = await site.Subscriptions.UpdateShippingAddressAsync(subscription.Id, SubscriptionRenewalTestHost.Address("FR"));

        result.Success.ShouldBe(linePricesIncludeTax, string.Join("; ", result.Messages.Select(m => m.Message)));
        (await site.GetSubscriptionAsync(invoice)).Amount.ShouldBe(subscription.Amount);
        site.AmountUpdates.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, 12, 6)]
    [InlineData(false, 10, 5)]
    public async Task AStoreThatChangesItsSetting_RenewsAsBefore(bool soldWithTax, int price, int deliveryCost)
    {
        var site = new SubscriptionRenewalTestHost(
            _fixture,
            new MerchelloSettings { PricesIncludeTax = soldWithTax, ShippingPricesIncludeTax = soldWithTax });
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: price, deliveryCost: deliveryCost, taxRate: 20m));

        site.Settings.PricesIncludeTax = !soldWithTax;
        site.Settings.ShippingPricesIncludeTax = !soldWithTax;

        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal.ShouldBe(18m);
        var renewal = await site.RenewAsync(subscription, site.BilledAtProvider);
        renewal.Total.ShouldBe(18m);
        renewal.Tax.ShouldBe(3m);
        renewal.PricesIncludeTax.ShouldBe(soldWithTax);
    }

    private async Task SetFrenchTaxAsync(decimal percentage)
    {
        await using var db = _fixture.CreateDbContext();
        var taxGroup = await db.TaxGroups.SingleAsync();
        db.TaxGroupRates.Add(new() { TaxGroupId = taxGroup.Id, CountryCode = "FR", TaxPercentage = percentage });
        await db.SaveChangesAsync();
    }

    private async Task ForgetTheRecordAsync(Guid subscriptionId)
    {
        await using var db = _fixture.CreateDbContext();
        var subscription = await db.Subscriptions.SingleAsync(s => s.Id == subscriptionId);
        subscription.ExtendedData = subscription.ExtendedData
            .Where(d => d.Key is not (Constants.ExtendedDataKeys.LinePricesIncludeTax or Constants.ExtendedDataKeys.SubscriptionRenewalShipping))
            .ToDictionary(d => d.Key, d => d.Value);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
