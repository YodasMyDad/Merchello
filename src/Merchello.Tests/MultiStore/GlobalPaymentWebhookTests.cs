using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Stores that share the global gateway account share its webhook URL too. The gateway sends events for all of them there,
/// so each must reach the store that owns the order. A store with its own account has its own URL.
/// </summary>
[Collection("Integration Tests")]
public class GlobalPaymentWebhookTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Alias = "stripe";

    private readonly HashSet<Guid> _storesWithOwnAccount = [];
    private readonly Mock<IPaymentProvider> _gateway = new();
    private MerchelloStore _defaultStore = null!;
    private MerchelloStore _otherStore = null!;
    private Guid? _scopeOfTheEvent;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var stores = fixture.GetService<IMerchelloMultiStoreService>();
        _otherStore = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "other", DisplayName = "Other" })).ResultObject!;
        _defaultStore = (await stores.GetDefaultStoreAsync()).ShouldNotBeNull();
        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Alias, DisplayName = "Stripe" });
        _gateway
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        fixture.DbContext.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private IStoreContext StoreContext => fixture.GetService<IStoreContext>();

    [Fact]
    public async Task PaymentForAnotherStoreWithTheGlobalAccount_IsRecorded()
    {
        var invoice = await CreateInvoiceAsync(_otherStore.Id);

        (await SendAsync(Paid(invoice), _defaultStore)).ShouldBe(200);
        (await SendAsync(Paid(invoice), _defaultStore)).ShouldBe(200);

        (await PaymentsAsync(invoice)).ShouldHaveSingleItem().TransactionId.ShouldBe("pi_1");
        StoreContext.CurrentStoreId.ShouldNotBe(_otherStore.Id, "the scope ends with the event");
    }

    [Fact]
    public async Task PaymentForTheDefaultStore_IsRecorded_WhenTheRequestBelongsToAnotherStore()
    {
        var invoice = await CreateInvoiceAsync(null);

        (await SendAsync(Paid(invoice), _otherStore)).ShouldBe(200);

        (await PaymentsAsync(invoice)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RefundThatOnlyNamesThePayment_ReachesItsStore()
    {
        var invoice = await CreateInvoiceAsync(_otherStore.Id);
        await SendAsync(Paid(invoice), _otherStore);

        (await SendAsync(
            new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.RefundCompleted,
                EventId = "evt_refund",
                TransactionId = "re_1",
                OriginalTransactionId = "pi_1",
                Amount = 40m,
                CurrencyCode = invoice.CurrencyCode
            },
            _defaultStore)).ShouldBe(200);

        (await PaymentsAsync(invoice)).Sum(p => p.Amount).ShouldBe(60m);
    }

    [Fact]
    public async Task SubscriptionEvent_ReachesTheStoreOfTheSubscription()
    {
        var subscriptionId = await CreateSubscriptionAsync(_otherStore.Id);

        (await SendAsync(
            new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.SubscriptionCancelled,
                EventId = "evt_sub",
                SubscriptionData = new SubscriptionWebhookData { ProviderSubscriptionId = "sub_other" }
            },
            _defaultStore)).ShouldBe(200);

        await using var db = fixture.CreateDbContext();
        (await db.Subscriptions.SingleAsync(s => s.Id == subscriptionId)).Status.ShouldBe(SubscriptionStatus.Cancelled);
    }

    [Theory]
    [InlineData(true)]  // The order's store has its own account: its events come to its own URL
    [InlineData(false)] // The event was signed for the account of one store, which says nothing about another store
    public async Task StoreWithItsOwnAccount_IsLeftAlone(bool isOwnerSeparate)
    {
        var invoice = await CreateInvoiceAsync(_otherStore.Id);
        _storesWithOwnAccount.Add(isOwnerSeparate ? _otherStore.Id : _defaultStore.Id);

        (await SendAsync(Paid(invoice), _defaultStore)).ShouldBe(200);

        (await PaymentsAsync(invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UrlOfOneStore_TakesNoEventsOfAnother()
    {
        var invoice = await CreateInvoiceAsync(_otherStore.Id);

        (await SendAsync(Paid(invoice), _defaultStore, isStoreUrl: true)).ShouldBe(200);

        (await PaymentsAsync(invoice)).ShouldBeEmpty();
    }

    private static WebhookProcessingResult Paid(Invoice invoice) => new()
    {
        Success = true,
        EventType = WebhookEventType.PaymentCompleted,
        EventId = "evt_paid",
        TransactionId = "pi_1",
        InvoiceId = invoice.Id,
        Amount = 100m,
        CurrencyCode = invoice.CurrencyCode
    };

    private async Task<int> SendAsync(WebhookProcessingResult result, MerchelloStore requestStore, bool isStoreUrl = false)
    {
        _gateway
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _scopeOfTheEvent = StoreContext.CurrentStoreId)
            .ReturnsAsync(result);
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync(Alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var hasOwnAccount = _storesWithOwnAccount.Contains(StoreContext.CurrentStoreId);
                return new RegisteredPaymentProvider(_gateway.Object, new PaymentProviderSetting
                {
                    ProviderAlias = Alias,
                    IsEnabled = true,
                    StoreId = hasOwnAccount ? StoreContext.CurrentStoreId : null
                });
            });
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            providers.Object,
            fixture.GetService<IPaymentService>(),
            fixture.GetService<IInvoiceService>(),
            new WebhookSecurityService(
                fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                fixture.GetService<IRateLimiter>(),
                NullLogger<WebhookSecurityService>.Instance,
                StoreContext),
            NullLogger<PaymentWebhookController>.Instance,
            StoreContext,
            fixture.GetService<IMerchelloMultiStoreService>(),
            fixture.GetService<ISubscriptionService>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        using var scope = StoreContext.BeginScope(requestStore.Id, requestStore.StoreKey, requestStore.IsDefault, isMultiStoreActive: true);
        var answer = isStoreUrl
            ? await controller.HandleStoreScopedWebhook(Alias, requestStore.StoreKey, CancellationToken.None)
            : await controller.HandleWebhook(Alias, CancellationToken.None);
        _scopeOfTheEvent.ShouldBe(requestStore.Id);
        fixture.DbContext.ChangeTracker.Clear();
        return answer.ShouldBeAssignableTo<ObjectResult>()!.StatusCode ?? 200;
    }

    private async Task<Invoice> CreateInvoiceAsync(Guid? storeId)
    {
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        invoice.StoreId = storeId;
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task<Guid> CreateSubscriptionAsync(Guid storeId)
    {
        var builder = fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Box", builder.CreateTaxGroup("Standard", 0m), builder.CreateProductType("Sub", "sub"));
        var product = builder.CreateProduct("SUB", root, 25m);
        var customer = builder.CreateCustomer("subscriber@example.com");
        await builder.SaveChangesAsync();
        var subscription = new Subscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeId,
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = Alias,
            ProviderSubscriptionId = "sub_other",
            PlanName = "Box",
            Status = SubscriptionStatus.Active,
            Amount = 25m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1
        };
        fixture.DbContext.Subscriptions.Add(subscription);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return subscription.Id;
    }

    private async Task<List<Payment>> PaymentsAsync(Invoice invoice)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync();
    }
}
