using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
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

    // The store raised the price at Braintree. Twice the old price looks like the wrong price above until staff synchronize it.
    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    public async Task ARaisedPrice_CanChangeItsQuantity_AfterSync(int unitPrice)
    {
        var (site, subscription) = await SubscribeAsync(billed: 2 * unitPrice);
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();
        (await GetShownAsync(site, subscription)).ShouldBe(3 * unitPrice);
    }

    [Theory]
    [InlineData(20, 30)]
    [InlineData(20, 40)]
    [InlineData(15, 30)]
    public async Task APriceRaisedInSteps_CanChangeItsQuantity_AfterSync(int first, int second)
    {
        var billed = 2m * first;
        var (site, subscription) = await SubscribeAsync(() => billed);
        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();
        billed = 2m * second;
        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();
        (await GetShownAsync(site, subscription)).ShouldBe(3 * second);
    }

    // The older version took the raised price over already. Its mistake looks the same when the quantity went up and back again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARaisedPriceFromAnOlderVersion_IsAccepted_UnlessTheQuantityWasChanged(bool wasQuantityChanged)
    {
        var (site, subscription) = await SubscribeAsync(billed: 40m);
        await SaveAsync(quantity: 2, unitAmount: 20m);
        if (wasQuantityChanged)
        {
            await using var db = _fixture.CreateDbContext();
            db.AuditTrailEntries.Add(new AuditTrailEntry
            {
                EntityType = "Subscription",
                EntityId = subscription.Id,
                ActionDescription = "Subscription quantity updated: Subscription quantity changed from 3 to 2."
            });
            await db.SaveChangesAsync();
        }

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBe(!wasQuantityChanged);
    }

    // An older version already charged 3 x 20.00 for what was sold for 10.00. Synchronizing does not make that right.
    [Theory]
    [InlineData(20)]
    [InlineData(60)]
    public async Task AWrongPriceThatIsCharged_StaysInDoubt_AfterSync(int savedUnitPrice)
    {
        var (site, subscription) = await SubscribeAsync(billed: 60m);
        await SaveAsync(quantity: 3, unitAmount: savedUnitPrice);

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 1)).Success.ShouldBeFalse();
    }

    // The confirmed price says nothing about another one that is saved later
    [Fact]
    public async Task AConfirmedPrice_IsOnlyThatPrice()
    {
        var (site, subscription) = await SubscribeAsync(billed: 40m);
        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();
        await SaveAsync(quantity: 1, unitAmount: 40m);

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 2)).Success.ShouldBeFalse();
    }

    // Saved as 12 x 120.00 by version 2.14.2. The 120.00 for all of them is less than a tenth of that.
    [Theory]
    [InlineData(120, OrderStatus.ReadyToFulfill)]
    [InlineData(100, OrderStatus.OnHold)]
    public async Task ManyItemsWithAWrongOldPrice_AreStillSent(int paid, OrderStatus expected)
    {
        var (site, subscription) = await SubscribeAsync(billed: 120m);
        await SaveAsync(quantity: 12, unitAmount: 120m);
        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.Subscriptions.SingleAsync();
            saved.ExtendedData = saved.ExtendedData.Where(item => item.Key != "SubscriptionRenewalShipping").ToDictionary();
            await db.SaveChangesAsync();
        }

        var order = (await site.RenewAsync(subscription, paid)).Orders!.Single();

        (order.Status, order.LineItems!.Single().Quantity).ShouldBe((expected, 12));
    }

    // 25.01 is no price for 2 equal items
    [Fact]
    public async Task Sync_DoesNotGuess()
    {
        var (site, subscription) = await SubscribeAsync(billed: 25.01m);

        (await site.Subscriptions.SyncFromProviderAsync(subscription.Id)).Success.ShouldBeTrue();

        (await GetShownAsync(site, subscription)).ShouldBe(20m);
    }

    private Task<(SubscriptionRenewalTestHost Site, Subscription Subscription)> SubscribeAsync(decimal? billed) => SubscribeAsync(() => billed);

    private async Task<(SubscriptionRenewalTestHost Site, Subscription Subscription)> SubscribeAsync(Func<decimal?> getBilled)
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            Capabilities = new SubscriptionProviderCapabilities { SupportsSubscriptions = true, SupportsQuantityChange = true, ReportsRenewalTotal = true },
            OnLookUp = id => getBilled() is { } billed
                ? new ProviderSubscriptionResult { Success = true, ProviderSubscriptionId = id, RenewalTotal = billed }
                : ProviderSubscriptionResult.Failed("No answer.")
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
