using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A renewal that was billed before a pause can be paid after it. The provider is still paused then.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionPausedRenewalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionPausedRenewalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    // PayPal reports no billing date, but does report when a subscription is active again
    [Theory]
    [InlineData(-3, null, true)]
    [InlineData(null, null, true)]
    [InlineData(null, 20, true)]
    [InlineData(1, null, false)]  // Billed after the pause, so the provider is active again
    [InlineData(null, -1, false)] // The pause was over by then
    [InlineData(-3, -1, false)]
    public async Task ARenewal_EndsAPause_OnlyWhenTheProviderIsActiveAgain(int? billedInDays, int? resumesInDays, bool isStillPaused)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        (await site.Subscriptions.PauseAsync(subscription.Id, InDays(resumesInDays))).Success.ShouldBeTrue();
        var paused = await LoadAsync();

        var renewal = await site.RenewAsync(subscription, 14m, periodStart: InDays(billedInDays));

        renewal.Payments!.Single().Amount.ShouldBe(14m);
        var after = await LoadAsync();
        (after.Status, after.IsPaused, after.PausedAt, after.ResumeAt).ShouldBe(isStillPaused
            ? (SubscriptionStatus.Paused, true, paused.PausedAt, paused.ResumeAt)
            : (SubscriptionStatus.Active, false, null, null));

        static DateTime? InDays(int? days) => days is { } count ? DateTime.UtcNow.AddDays(count) : null;
    }

    private async Task<Subscription> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Subscriptions.AsNoTracking().SingleAsync();
    }
}
