using Merchello.Core.Accounting.Factories;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Data;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// Opt-outs are read from every store. They may only stop an email: the checkouts that are handled stay those of the
/// current store.
/// </summary>
[Collection("Integration Tests")]
public class AbandonedCheckoutCrossStoreOptOutTests
{
    private readonly ServiceTestFixture _fixture;

    public AbandonedCheckoutCrossStoreOptOutTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task OptOutInAnotherStore_StopsTheEmail_AndNoOtherStoresCheckoutIsHandled()
    {
        var storeContext = _fixture.GetService<IStoreContext>();
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await stores.GetDefaultStoreAsync())!;
        var otherStore = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "optout-b", DisplayName = "Other" })).ResultObject!;
        AddCheckout(otherStore.Id, "left@example.com", AbandonedCheckoutStatus.Abandoned, isUnsubscribed: true);
        AddCheckout(defaultStore.Id, "left@example.com");
        var wanted = AddCheckout(defaultStore.Id, "stays@example.com");
        var foreign = AddCheckout(otherStore.Id, "foreign@example.com");
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var notified = new List<Guid>();
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(x => x.PublishAsync(It.IsAny<CheckoutAbandonedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedNotification, CancellationToken>((x, _) => notified.Add(x.AbandonedCheckoutId))
            .Returns(Task.CompletedTask);
        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisher.Object,
            Options.Create(new AbandonedCheckoutSettings()),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<AbandonedCheckoutService>.Instance,
            storeContext: storeContext,
            multiStoreService: stores);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            await service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));
        }

        notified.ShouldBe([wanted.Id]);
        (await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().SingleAsync(x => x.Id == foreign.Id))
            .Status.ShouldBe(AbandonedCheckoutStatus.Active);
    }

    private AbandonedCheckout AddCheckout(
        Guid storeId,
        string email,
        AbandonedCheckoutStatus status = AbandonedCheckoutStatus.Active,
        bool isUnsubscribed = false)
    {
        var basket = new BasketFactory().Create(null, "USD", "$");
        basket.StoreId = storeId;
        basket.LineItems.Add(LineItemFactory.CreateCustomLineItem(Guid.Empty, "Item", "ITEM-1", 10m, cost: 0m, quantity: 1, isTaxable: false, taxRate: 0m));
        _fixture.DbContext.Baskets.Add(basket);
        var checkout = new AbandonedCheckout
        {
            StoreId = storeId,
            BasketId = basket.Id,
            Email = email,
            Status = status,
            IsUnsubscribed = isUnsubscribed,
            LastActivityUtc = DateTime.UtcNow.AddDays(-1),
            BasketTotal = 10m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(checkout);
        return checkout;
    }
}
