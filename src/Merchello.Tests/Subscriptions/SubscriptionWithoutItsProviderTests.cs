using Merchello.Controllers;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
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

    /// <summary>Otherwise it could never end, and its customer could never be erased.</summary>
    [Theory]
    [InlineData("removed-provider", SubscriptionStatus.Active)]
    [InlineData("removed-provider", SubscriptionStatus.PastDue)]
    [InlineData("stripe", SubscriptionStatus.Active)]
    public async Task StaffWhoStoppedItAtTheProvider_CanCancelItInTheShop(string providerAlias, SubscriptionStatus before)
    {
        RefuseAtStripe();
        var id = await CreateAsync(providerAlias, before);
        (await _subscriptions.CancelAsync(id)).ShouldBeOfType<SubscriptionCancelResult>().IsProviderUnable.ShouldBeTrue();
        (await EraseCustomerAsync(id)).Success.ShouldBeFalse();

        (await _subscriptions.CancelStoppedAtProviderAsync(id, "The shop left the provider")).Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var stored = await db.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == id);
        (stored.Status, stored.CancelAtPeriodEnd, stored.NextBillingDate).ShouldBe((SubscriptionStatus.Cancelled, false, null));
        stored.CancelledAt.ShouldNotBeNull();
        (await db.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.EntityId == id && a.Action == AuditAction.Cancelled)).ActionDescription
            .ShouldBe($"Subscription 'Coffee' cancelled in the shop only. Payment provider '{providerAlias}' did not cancel it, and staff confirmed that they stopped it there themselves: The shop left the provider");
        (await EraseCustomerAsync(id)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ProviderThatCanCancelIt_IsStillTold()
    {
        var stripe = RefuseAtStripe();
        stripe.Setup(p => p.CancelSubscriptionAsync(It.IsAny<string>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_1", SubscriptionStatus.Cancelled));
        var id = await CreateAsync("stripe", SubscriptionStatus.Active);

        (await _subscriptions.CancelStoppedAtProviderAsync(id)).Success.ShouldBeTrue();

        stripe.Verify(p => p.CancelSubscriptionAsync(It.IsAny<string>(), false, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var db = _fixture.CreateDbContext();
        (await db.AuditTrailEntries.AsNoTracking().SingleAsync(a => a.EntityId == id && a.Action == AuditAction.Cancelled)).ActionDescription
            .ShouldBe("Subscription 'Coffee' cancelled.");
    }

    [Fact]
    public async Task CancellingInTheBackoffice_SaysThatItCanBeDoneInTheShop()
    {
        var controller = new SubscriptionsApiController(_subscriptions);
        var id = await CreateAsync("removed-provider", SubscriptionStatus.Active);

        var refused = (await controller.CancelSubscription(id)).ShouldBeOfType<ConflictObjectResult>().Value.ShouldBeOfType<SubscriptionCancelRefusedDto>();
        refused.CanCancelInShop.ShouldBeTrue();
        refused.Message.ShouldContain("removed-provider");

        (await controller.CancelStoppedSubscription(id)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SubscriptionDetailDto>()
            .Status.ShouldBe(SubscriptionStatus.Cancelled);
        (await controller.CancelSubscription(id)).ShouldBeOfType<BadRequestObjectResult>();
    }

    private Mock<ISubscriptionPaymentProvider> RefuseAtStripe()
    {
        var provider = new Mock<IPaymentProvider>();
        var stripe = provider.As<ISubscriptionPaymentProvider>();
        stripe.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities { SupportsCancelAtPeriodEnd = true });
        stripe.Setup(p => p.CancelSubscriptionAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Failed("No such subscription."));
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, setting: null));
        return stripe;
    }

    private async Task<CrudResult<CustomerErasureResultDto>> EraseCustomerAsync(Guid subscriptionId)
    {
        await using var db = _fixture.CreateDbContext();
        var customer = await db.Subscriptions.Where(s => s.Id == subscriptionId).Select(s => s.Customer!).AsNoTracking().SingleAsync();
        return await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "Asked for it",
            ConfirmationEmail = customer.Email
        });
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
