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
/// Braintree knows one price for all items together. Merchello must not take it for the price of one item.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionUnitPriceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionUnitPriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(2, 40)] // Stripe reports the price of one together with the quantity
    public async Task AnAmountWithoutAQuantity_IsNoPriceForOneItem(int? reportedQuantity, int expectedTotal)
    {
        var (site, subscription) = await SubscribeAsync(billed: 20m);

        await site.Subscriptions.ProcessStatusWebhookAsync(
            SubscriptionRenewalTestHost.ProviderAlias,
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId, Amount = 20m, Quantity = reportedQuantity, CurrencyCode = "GBP"
            },
            SubscriptionStatus.Active);

        (await GetShownAsync(site, subscription)).ShouldBe(expectedTotal);
    }

    [Fact]
    public async Task ARightPrice_CanChangeItsQuantity()
    {
        var (site, subscription) = await SubscribeAsync(billed: 20m);

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();

        (await GetShownAsync(site, subscription)).ShouldBe(30m);
    }

    // The price for 2 was saved as the price for 1. In the last case a new quantity was already charged with it.
    [Theory]
    [InlineData(2, "20")]
    [InlineData(2, null)]
    [InlineData(3, "60")]
    public async Task AWrongPrice_IsNeverChargedForAnotherQuantity(int quantity, string? billed)
    {
        var (site, subscription) = await SubscribeAsync(billed is null ? null : decimal.Parse(billed));
        await SaveAsync(quantity, unitAmount: 20m);

        var change = await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 1);

        change.Success.ShouldBeFalse();
        change.Messages.ShouldHaveSingleItem().Message!.ShouldContain("contact the store");
        site.QuantityUpdates.ShouldBeEmpty();
        (await site.GetAllSubscriptionsAsync()).Single().Quantity.ShouldBe(quantity);
    }

    [Fact]
    public async Task Sync_RepairsAWrongPrice()
    {
        var (site, subscription) = await SubscribeAsync(billed: 20m);
        await SaveAsync(quantity: 2, unitAmount: 20m);
        (await GetShownAsync(site, subscription)).ShouldBe(40m);

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await GetShownAsync(site, subscription)).ShouldBe(20m);
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();
        (await GetShownAsync(site, subscription)).ShouldBe(30m);
    }

    // 25.01 is no price for 2 equal items
    [Fact]
    public async Task Sync_DoesNotGuess()
    {
        var (site, subscription) = await SubscribeAsync(billed: 25.01m);

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await GetShownAsync(site, subscription)).ShouldBe(20m);
    }

    private async Task<(SubscriptionRenewalTestHost Site, Subscription Subscription)> SubscribeAsync(decimal? billed)
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            Capabilities = new SubscriptionProviderCapabilities { SupportsSubscriptions = true, SupportsQuantityChange = true, ReportsRenewalTotal = true },
            OnLookUp = id => billed == null
                ? ProviderSubscriptionResult.Failed("No answer.")
                : new ProviderSubscriptionResult { Success = true, ProviderSubscriptionId = id, RenewalTotal = billed }
        };
        return (site, await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, quantity: 2, hasFreeRenewalShipping: true)));
    }

    private async Task SaveAsync(int quantity, decimal unitAmount)
    {
        await using var db = _fixture.CreateDbContext();
        var saved = await db.Subscriptions.SingleAsync();
        (saved.Quantity, saved.Amount) = (quantity, unitAmount);
        await db.SaveChangesAsync();
    }

    private static async Task<decimal> GetShownAsync(SubscriptionRenewalTestHost site, Subscription subscription) =>
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal;
}
