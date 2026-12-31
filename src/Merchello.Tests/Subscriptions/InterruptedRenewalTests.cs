using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Tests.Accounting.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The site stops after a subscription renewal is paid and saved. The gateway's repeat is a duplicate, so the job has to
/// reserve the stock, send the order and tell the customer: each once, and nothing for an order that is not the same any more.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedRenewalTests : IClassFixture<ServiceTestFixture>
{
    private const int Quantity = 3;

    private static readonly string[] Announced = ["Email subscription.renewed", "Webhook subscription.renewed"];

    private readonly ServiceTestFixture _fixture;
    private readonly InterruptedSite _site;
    private readonly SubscriptionRenewalTestHost _shop;
    private readonly Mock<IInventoryService> _inventory = new();
    private readonly Mock<IFulfilmentSubmissionService> _fulfilment = new();
    private readonly List<Guid> _submitted = [];
    private Guid _providerId;
    private Moment _stopsAt;

    public enum Moment
    {
        Never,
        BeforeReserving,
        AfterReserving,
        BeforeSubmitting,
        AfterSubmitting,
        BeforeAnnouncing,
        BetweenEmailAndWebhook,
        AfterAnnouncing
    }

    public InterruptedRenewalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _site = new InterruptedSite(fixture);
        var inventory = _fixture.GetService<IInventoryService>();
        _inventory
            .Setup(i => i.ReserveStockDetailedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid product, Guid warehouse, int quantity, Guid? line, CancellationToken ct) =>
            {
                StopAt(Moment.BeforeReserving);
                var reserved = await inventory.ReserveStockDetailedAsync(product, warehouse, quantity, line, ct);
                StopAt(Moment.AfterReserving);
                return reserved;
            });
        _inventory
            .Setup(i => i.ReleaseReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((Guid product, Guid warehouse, int quantity, CancellationToken ct) =>
                inventory.ReleaseReservationAsync(product, warehouse, quantity, ct));
        _fulfilment
            .Setup(f => f.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (SubmitFulfilmentOrderParameters parameters, CancellationToken _) =>
            {
                StopAt(Moment.BeforeSubmitting);
                parameters.Source.ShouldBe(FulfilmentSubmissionSource.PaymentCreated);
                _submitted.Add(parameters.OrderId);
                await using var db = _fixture.CreateDbContext();
                var order = await db.Orders.SingleAsync(o => o.Id == parameters.OrderId);
                (order.Status, order.FulfilmentProviderConfigurationId) = (OrderStatus.Processing, _providerId);
                await db.SaveChangesAsync();
                StopAt(Moment.AfterSubmitting);
                return new CrudResult<Order>();
            });
        _shop = new SubscriptionRenewalTestHost(
            _fixture,
            inventoryService: _inventory.Object,
            fulfilment: _fulfilment.Object,
            scopeProvider: _site.ScopeProvider,
            notifications: _site);
    }

    [Theory]
    [InlineData(Moment.Never)]
    [InlineData(Moment.BeforeReserving)]
    [InlineData(Moment.AfterReserving)]
    [InlineData(Moment.BeforeSubmitting)]
    [InlineData(Moment.AfterSubmitting)]
    [InlineData(Moment.BeforeAnnouncing)]
    [InlineData(Moment.BetweenEmailAndWebhook)]
    [InlineData(Moment.AfterAnnouncing)]
    public async Task TheSiteStops_TheRestIsDoneLater_Once(Moment moment)
    {
        var (subscription, renewal) = await SubscribeAsync(stock: 10);

        await RenewAsync(renewal, stopsAt: moment);
        await RenewAsync(renewal); // The gateway's repeat
        await RunJobAsync();       // The one who did it can still be busy
        var order = await LoadOrderAsync(renewal);
        if (moment == Moment.BeforeReserving)
        {
            order.Status.ShouldBe(OrderStatus.ReadyToFulfill);
            UnreservedStock.Has(order).ShouldBeTrue("the order says that it has no stock");
        }

        await _site.LetTimePassAsync();
        await RunJobAsync();
        await _site.LetTimePassAsync();
        await RunJobAsync();

        order = await LoadOrderAsync(renewal);
        order.Status.ShouldBe(OrderStatus.Processing);
        UnreservedStock.Has(order).ShouldBeFalse();
        (await ReadStockAsync()).ShouldBe((10, Quantity));
        _submitted.ShouldBe([order.Id]);
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        (await _site.GetDeliveriesAsync()).ShouldAllBe(d => d.EntityId == subscription.Id);
        order.Invoice!.ExtendedData.ShouldNotContainKey(UnfinishedWork.RenewalKey);
        order.Invoice.Notes.ShouldNotContain(n => n.Description!.Contains("The site stopped"));
    }

    [Fact]
    public async Task SavingTheStockCheckLosesADeadlock_TheOrderIsStillSentAtOnce()
    {
        var (_, renewal) = await SubscribeAsync(stock: 10);
        var deadlock = new DeadlockOnce(_fixture.DbContext.Database.IsSqlite() ? "UPDATE \"merchelloOrders\" SET" : "UPDATE [merchelloOrders] SET");
        var shop = new SubscriptionRenewalTestHost(
            _fixture,
            inventoryService: _inventory.Object,
            fulfilment: _fulfilment.Object,
            scopeProvider: _fixture.CreateScopeProvider(deadlock),
            notifications: _site);

        (await shop.Subscriptions.ProcessRenewalWebhookAsync(SubscriptionRenewalTestHost.ProviderAlias, renewal)).Success.ShouldBeTrue();

        deadlock.Count.ShouldBe(1);
        var order = await LoadOrderAsync(renewal);
        _submitted.ShouldBe([order.Id]);
        UnreservedStock.Has(order).ShouldBeFalse();
        (await ReadStockAsync()).ShouldBe((10, Quantity));
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
    }

    [Theory]
    [InlineData(Moment.BeforeReserving)]
    [InlineData(Moment.AfterReserving)]
    public async Task OnlyEnoughForABackorder_TheOrderWaitsForStock(Moment moment)
    {
        var (_, renewal) = await SubscribeAsync(stock: 1, allowBackorder: true);
        await RenewAsync(renewal, moment);
        await _site.LetTimePassAsync();

        await RunJobAsync();

        var order = await LoadOrderAsync(renewal);
        order.Status.ShouldBe(OrderStatus.AwaitingStock);
        UnreservedStock.Has(order).ShouldBeFalse();
        (await ReadStockAsync()).ShouldBe((1, Quantity));
        _submitted.ShouldBeEmpty();
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
    }

    [Fact]
    public async Task NotEnoughStock_TheOrderIsHeld()
    {
        var (_, renewal) = await SubscribeAsync(stock: 1);
        await RenewAsync(renewal, Moment.BeforeReserving);
        await _site.LetTimePassAsync();

        await RunJobAsync();

        var order = await LoadOrderAsync(renewal);
        order.Status.ShouldBe(OrderStatus.OnHold);
        UnreservedStock.Get(order).Values.ShouldBe([Quantity]);
        (await ReadStockAsync()).ShouldBe((1, 0));
        _submitted.ShouldBeEmpty();
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
    }

    /// <summary>Staff cancel the order while nobody is busy with it. The stock ends as if it was never ordered.</summary>
    [Theory]
    [InlineData(Moment.BeforeReserving)]
    [InlineData(Moment.AfterReserving)]
    [InlineData(Moment.BeforeSubmitting)]
    public async Task ItIsCancelledInTheMeantime_NoStockIsKeptOrGivenAway(Moment moment)
    {
        var (_, renewal) = await SubscribeAsync(stock: 10, reservedForOthers: 4);
        await RenewAsync(renewal, moment);
        var order = await LoadOrderAsync(renewal);
        (await _site.Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = order.InvoiceId, Reason = "Not wanted" })).Success.ShouldBeTrue();
        await _site.LetTimePassAsync();
        _site.Published.Clear();

        await RunJobAsync();
        await RunJobAsync();

        (await ReadStockAsync()).ShouldBe((10, 4));
        await ShouldBeLeftAloneAsync(renewal);
    }

    [Theory]
    [InlineData("the invoice is cancelled")]
    [InlineData("an order is cancelled")]
    [InlineData("it is refunded")]
    [InlineData("staff changed it")]
    [InlineData("the customer is erased")]
    [InlineData("staff process it")]
    public async Task TheOrderIsNotTheSameAnyMore_ItIsLeftAlone_AndStaffAreTold(string change)
    {
        var (_, renewal) = await SubscribeAsync(stock: 10);
        await RenewAsync(renewal, Moment.BeforeReserving);
        await _site.LetTimePassAsync();
        var order = await LoadOrderAsync(renewal);
        if (change == "staff process it")
        {
            await using var db = _fixture.CreateDbContext();
            (await db.Orders.SingleAsync(o => o.Id == order.Id)).Status = OrderStatus.Processing;
            await db.SaveChangesAsync();
        }
        else
        {
            await InterruptedAnnouncementTests.ChangeAsync(_fixture, order.InvoiceId, change);
        }

        await RunJobAsync();
        await RunJobAsync();

        (await ReadStockAsync()).ShouldBe((10, 0));
        await ShouldBeLeftAloneAsync(renewal);
    }

    /// <summary>The second server starts at the worst moment: while the first is reserving, and while it is sending.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoServersRunTheJobAtOnce_ItIsDoneOnce(bool whileAnnouncing)
    {
        var (_, renewal) = await SubscribeAsync(stock: 10);
        await RenewAsync(renewal, Moment.BeforeReserving);
        await _site.LetTimePassAsync();
        var others = 0;
        var other = new InterruptedSite(_fixture);
        async Task RunOtherServerAsync()
        {
            others++;
            await other.RunJobAsync(_fixture.GetService<IInventoryService>(), _fulfilment.Object, _shop.DigitalProducts.Object);
        }

        if (whileAnnouncing)
        {
            _site.OnPublishing = _ => RunOtherServerAsync();
            await RunJobAsync();
        }
        else
        {
            await InterruptedSite.RunAtOnceAsync(RunJobAsync, RunOtherServerAsync);
        }

        others.ShouldBeGreaterThan(0);
        (await ReadStockAsync()).ShouldBe((10, Quantity));
        _submitted.Count.ShouldBe(1);
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        _site.Published.Concat(other.Published).ShouldBe([nameof(SubscriptionRenewedNotification)]);
    }

    /// <summary>The links were made, and the site stopped before the customer got them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadsThatWereMade_AreSentLater_Once(bool isEmailStored)
    {
        await _site.SubscribeToAsync("digital.delivered");
        var (_, renewal) = await SubscribeAsync(stock: 10, isBundle: true);
        var hasLinks = false;
        _shop.DigitalProducts
            .Setup(d => d.CreateDownloadLinksWithStatusAsync(It.IsAny<CreateDownloadLinksParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateDownloadLinksParameters parameters, CancellationToken _) =>
            {
                var isNew = !hasLinks;
                hasLinks = true;
                return new CrudResult<CreateDownloadLinksResult>
                {
                    ResultObject = new CreateDownloadLinksResult
                    {
                        Links = [new DownloadLink { InvoiceId = parameters.InvoiceId }],
                        CreatedNewLinks = isNew
                    }
                };
            });
        if (isEmailStored)
        {
            _site.StopsBetweenEmailsAndWebhooks = typeof(DigitalProductDeliveredNotification);
        }
        else
        {
            _site.StopsBefore = typeof(DigitalProductDeliveredNotification);
        }

        await RenewAsync(renewal);
        _site.Start();
        hasLinks.ShouldBeTrue();
        await _site.LetTimePassAsync();

        await RunJobAsync();
        await _site.LetTimePassAsync();
        await RunJobAsync();

        (await _site.GetOutboxAsync()).ShouldBe(["Email digital.delivered", .. Announced[..1], "Webhook digital.delivered", .. Announced[1..]]);
    }

    /// <summary>What was sent for the next renewal says nothing about this one.</summary>
    [Fact]
    public async Task TheNextRenewalCameFirst_BothAreAnnounced()
    {
        var (_, renewal) = await SubscribeAsync(stock: 10);
        await RenewAsync(renewal, Moment.BeforeReserving);
        await RenewAsync(new SubscriptionWebhookData
        {
            ProviderSubscriptionId = renewal.ProviderSubscriptionId,
            ProviderInvoiceId = "in_next",
            CurrencyCode = "GBP"
        });
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        await _site.LetTimePassAsync();

        await RunJobAsync();

        (await _site.GetOutboxAsync()).ShouldBe([Announced[0], Announced[0], Announced[1], Announced[1]]);
        (await ReadStockAsync()).ShouldBe((10, 2 * Quantity));
    }

    /// <summary>A renewal from before the upgrade looks the same, but has no mark.</summary>
    [Fact]
    public async Task ARenewalWithoutTheMark_IsLeftAsItIs()
    {
        var (_, renewal) = await SubscribeAsync(stock: 10);
        await RenewAsync(renewal, Moment.BeforeReserving);
        var order = await LoadOrderAsync(renewal);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == order.InvoiceId)).ExtendedData = [];
            await db.SaveChangesAsync();
        }

        await RunJobAsync();

        (await ReadStockAsync()).ShouldBe((10, 0));
        _submitted.ShouldBeEmpty();
        _site.Published.ShouldBeEmpty();
    }

    private void StopAt(Moment moment)
    {
        if (_stopsAt == moment)
        {
            throw _site.Stop();
        }
    }

    private Task RunJobAsync() => _site.RunJobAsync(_inventory.Object, _fulfilment.Object, _shop.DigitalProducts.Object);

    private async Task<(Subscription Subscription, SubscriptionWebhookData Renewal)> SubscribeAsync(
        int stock,
        bool allowBackorder = false,
        int reservedForOthers = 0,
        bool isBundle = false)
    {
        var subscription = await _shop.SubscribeAsync(await _shop.CreateOrderAsync(quantity: Quantity));
        await using (var db = _fixture.CreateDbContext())
        {
            var row = await db.ProductWarehouses.SingleAsync();
            (row.Stock, row.ReservedStock, row.AllowBackorder) = (stock, reservedForOthers, allowBackorder);
            if (isBundle)
            {
                (await db.Products.SingleAsync()).IsBundle = true;
            }

            await db.SaveChangesAsync();
        }

        var data = _fixture.CreateDataBuilder();
        _providerId = data.CreateFulfilmentProviderConfiguration().Id;
        await data.SaveChangesAsync();
        await _site.SubscribeToAsync("subscription.renewed");
        _site.Published.Clear();
        return (subscription, new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subscription.ProviderSubscriptionId,
            ProviderInvoiceId = "in_renewal",
            CurrencyCode = "GBP"
        });
    }

    private async Task RenewAsync(SubscriptionWebhookData renewal, Moment stopsAt = Moment.Never)
    {
        _stopsAt = stopsAt;
        switch (stopsAt)
        {
            case Moment.BeforeAnnouncing:
                _site.StopsBefore = typeof(SubscriptionRenewedNotification);
                break;
            case Moment.BetweenEmailAndWebhook:
                _site.StopsBetweenEmailsAndWebhooks = typeof(SubscriptionRenewedNotification);
                break;
            case Moment.AfterAnnouncing:
                _site.StopsAfter = typeof(SubscriptionRenewedNotification);
                break;
        }

        (await _shop.Subscriptions.ProcessRenewalWebhookAsync(SubscriptionRenewalTestHost.ProviderAlias, renewal)).Success.ShouldBeTrue();
        if (stopsAt != Moment.Never)
        {
            _site.Start();
            _stopsAt = Moment.Never;
        }
    }

    private async Task ShouldBeLeftAloneAsync(SubscriptionWebhookData renewal)
    {
        _submitted.ShouldBeEmpty();
        (await _site.GetOutboxAsync()).ShouldBeEmpty();
        var order = await LoadOrderAsync(renewal);
        order.Invoice!.ExtendedData.ShouldNotContainKey(UnfinishedWork.RenewalKey);
        order.Invoice.Notes.Count(n => n is { Author: "System", VisibleToCustomer: false } && n.Description!.Contains("The site stopped")).ShouldBe(1);
    }

    private async Task<Order> LoadOrderAsync(SubscriptionWebhookData renewal)
    {
        await using var db = _fixture.CreateDbContext();
        var invoiceId = await db.SubscriptionInvoices
            .Where(si => si.ProviderInvoiceId == renewal.ProviderInvoiceId)
            .Select(si => si.InvoiceId)
            .SingleAsync();
        return await db.Orders.AsNoTracking().Include(o => o.LineItems).Include(o => o.Invoice).SingleAsync(o => o.InvoiceId == invoiceId);
    }

    private async Task<(int Stock, int Reserved)> ReadStockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync();
        return (row.Stock, row.ReservedStock);
    }
}
