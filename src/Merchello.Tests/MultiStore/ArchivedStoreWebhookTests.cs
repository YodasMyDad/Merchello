using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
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
using Merchello.Tests.Payments.Providers;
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
/// The gateway and the warehouse go on sending events for the orders and subscriptions of a store after it is archived.
/// </summary>
[Collection("Integration Tests")]
public class ArchivedStoreWebhookTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private MerchelloStore _store = null!;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var stores = fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        _store = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "closed", DisplayName = "Closed" })).ResultObject!;
        (await stores.ArchiveStoreAsync(_store.Id)).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private IStoreContext StoreContext => fixture.GetService<IStoreContext>();

    [Fact]
    public async Task RenewalOfAnArchivedStore_IsRecorded()
    {
        await CreateSubscriptionAsync();
        var (payload, headers) = Renewal();

        (await PostPaymentAsync("closed", payload, headers)).ShouldBe(200);

        await using var db = fixture.CreateDbContext();
        var invoice = (await db.Invoices.AsNoTracking().Include(i => i.Payments).ToListAsync()).ShouldHaveSingleItem();
        invoice.StoreId.ShouldBe(_store.Id);
        invoice.Payments.ShouldNotBeNull().ShouldHaveSingleItem().Amount.ShouldBe(25m);
    }

    [Fact]
    public async Task ArchivedStore_StillRefusesAForgedEvent()
    {
        await CreateSubscriptionAsync();
        var (payload, _) = Renewal();

        (await PostPaymentAsync("closed", payload, new() { ["Stripe-Signature"] = "t=1,v1=00" })).ShouldBe(400);

        await using var db = fixture.CreateDbContext();
        (await db.Invoices.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task UnknownStoreKey_IsNotFound()
    {
        var (payload, headers) = Renewal();

        (await PostPaymentAsync("nobody", payload, headers)).ShouldBe(404);
        (await PostFulfilmentAsync("nobody")).Status.ShouldBe(404);
    }

    [Fact]
    public async Task FulfilmentEventOfAnArchivedStore_IsProcessedInThatStore()
    {
        var (status, store) = await PostFulfilmentAsync("closed");

        status.ShouldBe(200);
        store.ShouldBe(_store.Id);
    }

    private static (string Payload, Dictionary<string, string> Headers) Renewal() => new StripeInvoiceWebhook
    {
        SubscriptionId = "sub_closed",
        Reason = "subscription_cycle",
        Paid = 2500,
        Total = 2500,
        Lines = [new(2500, Start: DateTime.UtcNow, End: DateTime.UtcNow.AddMonths(1))]
    }.CreateRequest();

    private async Task<int> PostPaymentAsync(string storeKey, string payload, Dictionary<string, string> headers)
    {
        var stripe = await new FakeStripeApi().CreateProviderAsync();
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RegisteredPaymentProvider(
                stripe,
                new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, StoreId = StoreContext.CurrentStoreId }));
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
            ControllerContext = new ControllerContext { HttpContext = CreateRequest(payload, headers) }
        };

        var answer = await controller.HandleStoreScopedWebhook("stripe", storeKey);
        fixture.DbContext.ChangeTracker.Clear();
        return answer.ShouldBeAssignableTo<ObjectResult>()!.StatusCode ?? 200;
    }

    private async Task<(int Status, Guid? Store)> PostFulfilmentAsync(string storeKey)
    {
        Guid? store = null;
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob", SupportsWebhooks = true });
        provider.Setup(p => p.ValidateWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        provider
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<HttpRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => store = StoreContext.CurrentStoreId)
            .ReturnsAsync(new FulfilmentWebhookResult { Success = true });
        var providers = new Mock<IFulfilmentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync("shipbob", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, null));
        var controller = new FulfilmentWebhookController(
            providers.Object,
            fixture.GetService<IFulfilmentService>(),
            NullLogger<FulfilmentWebhookController>.Instance,
            storeContext: StoreContext,
            multiStoreService: fixture.GetService<IMerchelloMultiStoreService>())
        {
            ControllerContext = new ControllerContext { HttpContext = CreateRequest("{}", []) }
        };

        var answer = await controller.HandleStoreScopedWebhook("shipbob", storeKey);
        return (answer.ShouldBeAssignableTo<ObjectResult>()!.StatusCode ?? 200, store);
    }

    private static DefaultHttpContext CreateRequest(string payload, Dictionary<string, string> headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    private async Task CreateSubscriptionAsync()
    {
        var builder = fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Box", builder.CreateTaxGroup("Standard", 0m), builder.CreateProductType("Sub", "sub"));
        var product = builder.CreateProduct("SUB", root, 25m);
        var customer = builder.CreateCustomer("subscriber@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.Subscriptions.Add(new Subscription
        {
            Id = Guid.NewGuid(),
            StoreId = _store.Id,
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_closed",
            PlanName = "Box",
            Status = SubscriptionStatus.Active,
            Amount = 25m,
            CurrencyCode = "GBP",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1
        });
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }
}
