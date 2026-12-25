using Merchello.Core;
using Merchello.Core.Shared.Models;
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
/// The portal and the Backoffice send the total that was agreed to. Other callers send none and get the quantity they asked for.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionQuantityPriceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionQuantityPriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Theory]
    [InlineData(true, false, 14, 34)]
    [InlineData(false, false, 10, 30)]
    [InlineData(true, true, 14, 34)]
    public async Task AnotherTotalThanTheRealOne_ChangesNothing_UntilItIsAgreedTo(bool hasDelivery, bool isManual, int oldTotal, int newTotal)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, hasDelivery, isManual);

        foreach (var wrong in new[] { oldTotal, newTotal - 1m, newTotal + 1m })
        {
            var asked = await SetQuantityAsync(site, subscription, 3, wrong);
            asked.Success.ShouldBeFalse();
            (asked.RequiredConfirmation!.CurrentRenewalTotal, asked.RequiredConfirmation.NewRenewalTotal).ShouldBe((oldTotal, newTotal));
        }

        (site.AmountUpdates.Count, site.QuantityUpdates.Count).ShouldBe((0, 0));
        (await site.GetAllSubscriptionsAsync()).Single().Quantity.ShouldBe(1);

        var agreed = await SetQuantityAsync(site, subscription, 3, newTotal);

        agreed.Success.ShouldBeTrue();
        agreed.RequiredConfirmation.ShouldBeNull();
        (site.AmountUpdates.Count + site.QuantityUpdates.Count).ShouldBe(isManual ? 0 : 1);
        var saved = (await site.GetAllSubscriptionsAsync()).Single();
        (saved.Quantity, saved.GetRenewalTotal()).ShouldBe((3, (decimal)newTotal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutATotal_TheQuantityIsSavedAsBefore(bool hasDelivery)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, hasDelivery);

        (await SetQuantityAsync(site, subscription, 3, confirmedTotal: null)).Success.ShouldBeTrue();
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 4)).Success.ShouldBeTrue();

        (await site.GetAllSubscriptionsAsync()).Single().Quantity.ShouldBe(4);
    }

    // The price of a manual subscription from before the delivery terms has its delivery cost next to it
    [Fact]
    public async Task AnOldManualSubscription_CountsItsDelivery()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, hasDelivery: true, isManual: true, hasTerms: false);

        (await SetQuantityAsync(site, subscription, 2, 14m)).RequiredConfirmation!.NewRenewalTotal.ShouldBe(24m);
        (await SetQuantityAsync(site, subscription, 2, 24m)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task AQuantityTheProviderCannotBill_IsRefusedWithoutAQuestion()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, hasDelivery: true);
        site.Capabilities = new() { SupportsSubscriptions = true, SupportsQuantityChange = true, SupportsRenewalShipping = false };

        var refused = await SetQuantityAsync(site, subscription, 3, 14m);

        refused.Success.ShouldBeFalse();
        refused.RequiredConfirmation.ShouldBeNull();
    }

    // An own implementation from before the total existed
    [Fact]
    public async Task AnotherImplementation_IsStillAskedToChangeTheQuantity()
    {
        var service = new Mock<ISubscriptionService> { CallBase = true };
        var saved = new Subscription();
        service
            .Setup(s => s.UpdateQuantityAsync(It.IsAny<Guid>(), 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = saved });

        var result = await service.Object.UpdateQuantityAsync(
            new UpdateSubscriptionQuantityParameters { SubscriptionId = Guid.NewGuid(), Quantity = 3 });

        result.ResultObject.ShouldBeSameAs(saved);
    }

    private async Task<Subscription> SubscribeAsync(
        SubscriptionRenewalTestHost site,
        bool hasDelivery,
        bool isManual = false,
        bool hasTerms = true)
    {
        var subscription = await site.SubscribeAsync(
            await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, hasFreeRenewalShipping: !hasDelivery));
        if (isManual)
        {
            await using var db = _fixture.CreateDbContext();
            var saved = await db.Subscriptions.SingleAsync();
            saved.PaymentProviderAlias = Constants.PaymentProviders.Aliases.Manual;
            if (!hasTerms)
            {
                saved.ExtendedData = saved.ExtendedData
                    .Where(x => x.Key != Constants.ExtendedDataKeys.SubscriptionRenewalShipping)
                    .ToDictionary(x => x.Key, x => x.Value);
            }

            await db.SaveChangesAsync();
        }

        return subscription;
    }

    private static Task<SubscriptionRenewalChangeResult> SetQuantityAsync(
        SubscriptionRenewalTestHost site,
        Subscription subscription,
        int quantity,
        decimal? confirmedTotal) =>
        site.Subscriptions.UpdateQuantityAsync(new UpdateSubscriptionQuantityParameters
        {
            SubscriptionId = subscription.Id,
            Quantity = quantity,
            ConfirmedRenewalTotal = confirmedTotal
        });
}
