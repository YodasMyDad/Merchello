using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Payments.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// Notifications about something that is saved while the invoice is locked are handled after the release.
/// </summary>
[Collection("Integration Tests")]
public class HeldBackNotificationTests(SiteHandlersFixture fixture) : IClassFixture<SiteHandlersFixture>
{
    [Fact]
    public async Task HandlersRunAfterTheRelease_InOrder_InTheStoreOfThePublisher_AlsoWhenOneFails()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var publisher = fixture.GetService<IMerchelloNotificationPublisher>();
        var store = fixture.GetService<IStoreContext>();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var log = new List<string>();
        fixture.Handlers.On<TaxGroupCreatedNotification>(async n =>
        {
            Log(n.TaxGroup.Name);
            await publisher.PublishAsync(new TaxGroupSavedNotification(n.TaxGroup));
            throw new InvalidOperationException("A fault of the site");
        });
        fixture.Handlers.On<TaxGroupSavedNotification>(n =>
        {
            Log($"saved {n.TaxGroup.Name}");
            return Task.CompletedTask;
        });

        await InvoicePaymentLocks.ExecuteLockedAsync(Guid.NewGuid(), async () =>
        {
            using (store.BeginScope(first, "first"))
            {
                await publisher.PublishAsync(Created("a"));
            }

            using (store.BeginScope(second, "second"))
            {
                await publisher.PublishAsync(Created("b"));
            }

            log.Add("work done");
            return true;
        });

        log.ShouldBe(["work done", $"a {first}", $"saved a {first}", $"b {second}", $"saved b {second}"]);
        store.CurrentStoreId.ShouldBe(Guid.Empty);

        void Log(string? what) => log.Add($"{what} {store.CurrentStoreId}");
        static TaxGroupCreatedNotification Created(string name) => new(new() { Name = name });
    }

    /// <summary>
    /// A handler may need the lock of a draft, a shipment or an invoice, whichever of them the publisher has. The locks
    /// that come first in the order may stay taken.
    /// </summary>
    [Theory]
    [InlineData("invoice", true)]
    [InlineData("shipment", true)]
    [InlineData("draft", true)]
    [InlineData("basket", false)]
    [InlineData("credit", false)]
    public async Task HandlersWaitForTheRelease_OfEveryLockThatAHandlerMayNeed(string name, bool shouldWait)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var publisher = fixture.GetService<IMerchelloNotificationPublisher>();
        var isHandled = false;
        fixture.Handlers.On<TaxGroupCreatedNotification>(_ =>
        {
            isHandled = true;
            return Task.CompletedTask;
        });

        var isHandledInside = await LockAsync(async () =>
        {
            await publisher.PublishAsync(new TaxGroupCreatedNotification(new() { Name = "a" }));
            return isHandled;
        });

        isHandledInside.ShouldBe(!shouldWait);
        isHandled.ShouldBeTrue();

        Task<bool> LockAsync(Func<Task<bool>> work) => name switch
        {
            "invoice" => InvoicePaymentLocks.ExecuteLockedAsync(Guid.NewGuid(), work),
            "shipment" => OrderShipmentLocks.ExecuteLockedAsync(Guid.NewGuid(), work),
            "draft" => DraftOrderLocks.ExecuteLockedAsync(Guid.NewGuid(), work),
            "basket" => BasketCheckoutLocks.ExecuteLockedAsync(Guid.NewGuid(), work),
            _ => CustomerCreditLocks.ExecuteLockedAsync(Guid.NewGuid(), work)
        };
    }
}
