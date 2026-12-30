using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The package of a payment provider was removed, but the provider goes on charging its subscriptions. The shop must not say
/// that one was cancelled when the provider was never told.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionWithoutItsProviderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ISubscriptionService _subscriptions;

    public SubscriptionWithoutItsProviderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _subscriptions = fixture.GetService<ISubscriptionService>();
    }

    [Theory]
    [InlineData("removed-provider", false)]
    [InlineData("manual", true)]
    public async Task CancellingPausingAndResuming_AreRefused_WhenTheProviderCannotBeTold(string providerAlias, bool isDone)
    {
        await ShouldBeAsync(SubscriptionStatus.Active, SubscriptionStatus.Cancelled, id => _subscriptions.CancelAsync(id, cancelAtPeriodEnd: false));
        await ShouldBeAsync(SubscriptionStatus.Active, SubscriptionStatus.Active, id => _subscriptions.CancelAsync(id));
        await ShouldBeAsync(SubscriptionStatus.Active, SubscriptionStatus.Paused, id => _subscriptions.PauseAsync(id));
        await ShouldBeAsync(SubscriptionStatus.Paused, SubscriptionStatus.Active, id => _subscriptions.ResumeAsync(id));

        async Task ShouldBeAsync(SubscriptionStatus before, SubscriptionStatus after, Func<Guid, Task<CrudResult<Subscription>>> change)
        {
            var id = await CreateAsync(providerAlias, before);

            var result = await change(id);

            result.Success.ShouldBe(isDone);
            await using var db = _fixture.CreateDbContext();
            var stored = await db.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == id);
            stored.Status.ShouldBe(isDone ? after : before);
            stored.IsPaused.ShouldBe(stored.Status == SubscriptionStatus.Paused);
            if (!isDone)
            {
                result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain(providerAlias);
                stored.CancelAtPeriodEnd.ShouldBeFalse();
                stored.CancelledAt.ShouldBeNull();
            }
        }
    }

    private async Task<Guid> CreateAsync(string providerAlias, SubscriptionStatus status)
    {
        var data = _fixture.CreateDataBuilder();
        var product = data.CreateProduct("Coffee every month", data.CreateProductRoot("Coffee"), price: 20m);
        var customer = data.CreateCustomer($"{Guid.NewGuid():N}@example.com");
        await data.SaveChangesAsync();
        var subscription = new Subscription
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Coffee",
            PaymentProviderAlias = providerAlias,
            ProviderSubscriptionId = $"sub_{Guid.NewGuid():N}",
            Status = status,
            IsPaused = status == SubscriptionStatus.Paused,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 20m,
            AmountInStoreCurrency = 20m,
            CurrencyCode = "GBP",
            Quantity = 1
        };
        _fixture.DbContext.Subscriptions.Add(subscription);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return subscription.Id;
    }
}
