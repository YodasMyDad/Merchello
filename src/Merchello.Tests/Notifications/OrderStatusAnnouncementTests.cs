using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Handlers;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.Fulfilment;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// Every real change of order status is announced once, after it is saved. The changes that earlier versions made
/// silently reach webhooks and the timeline but start no message to the customer, so an upgrade sends no new emails.
/// Runs the real handlers: the timeline note proves the announcement, the outbound queue shows what it started.
/// </summary>
[Collection("Integration Tests")]
public class OrderStatusAnnouncementTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public OrderStatusAnnouncementTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ProviderReportsAShipment_AnnouncedOnceWithoutAStatusEmail_ShipmentEmailsAreSent()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();

        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);

        await AssertSilentForTheCustomerAsync(scenario.InvoiceId, "Processing to Shipped: Shipments changed");
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(
            [Constants.EmailTopics.ShipmentCreated, Constants.EmailTopics.ShipmentShipped],
            ignoreOrder: true);
    }

    [Fact]
    public async Task ShipmentsMadeAndDeliveredByStaff_EachChangeIsAnnouncedOnce()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();
        var shipments = _fixture.GetService<IShipmentService>();
        var lines = await _fixture.DbContext.Orders.Where(o => o.Id == scenario.OrderId)
            .SelectMany(o => o.LineItems!).ToDictionaryAsync(li => li.Id, li => li.Quantity);

        var created = await shipments.CreateShipmentAsync(new CreateShipmentParameters { OrderId = scenario.OrderId, LineItems = lines });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        foreach (var status in new[] { ShipmentStatus.Shipped, ShipmentStatus.Delivered })
        {
            (await shipments.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
            {
                ShipmentId = created.ResultObject!.Id,
                NewStatus = status
            })).Success.ShouldBeTrue();
        }

        await AssertSilentForTheCustomerAsync(scenario.InvoiceId,
            "Processing to Shipped: Shipments changed", "Shipped to Completed: Shipments changed");
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(
            [Constants.EmailTopics.ShipmentCreated, Constants.EmailTopics.ShipmentShipped, Constants.EmailTopics.ShipmentDelivered],
            ignoreOrder: true);
    }

    [Fact]
    public async Task ShipmentDeleted_OrderGoingBackIsAnnouncedOnce()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        var shipmentId = (await scenario.GetOrderAsync()).Shipments!.Single().Id;
        await _fixture.DbContext.Shipments.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ShipmentStatus.Preparing));
        await SubscribeAsync();
        var before = await GetStatusNotesAsync(scenario.InvoiceId);

        (await _fixture.GetService<IShipmentService>().DeleteShipmentAsync(shipmentId)).ShouldBeTrue();

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldNotBe(OrderStatus.Shipped);
        (await GetStatusNotesAsync(scenario.InvoiceId)).Except(before)
            .ShouldBe([$"Order status changed from Shipped to {order.Status}: Shipments changed"]);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldNotContain(Constants.EmailTopics.OrderStatusChanged);
    }

    [Fact]
    public async Task OrderSentToTheProvider_AnnouncedOnce()
    {
        var scenario = await CreateUnsentAsync(FulfilmentOrderResult.Succeeded("777"));
        await SubscribeAsync();

        var result = await _fixture.GetService<IFulfilmentService>().SubmitOrderAsync(scenario.OrderId);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await AssertSilentForTheCustomerAsync(scenario.InvoiceId, "ReadyToFulfill to Processing: Sent to the fulfilment provider");
    }

    [Fact]
    public async Task SubmissionFailsAgainAndAgain_OnlyRealChangesAreAnnounced()
    {
        var refused = new FulfilmentOrderResult { Success = false, ErrorCode = "ConfigurationError", ErrorMessage = "Bad address" };
        var scenario = await CreateUnsentAsync(refused, refused, refused, FulfilmentOrderResult.Succeeded("777"));
        var fulfilment = _fixture.GetService<IFulfilmentService>();

        await fulfilment.SubmitOrderAsync(scenario.OrderId);
        var afterFirst = await GetStatusNotesAsync(scenario.InvoiceId);
        await fulfilment.RetrySubmissionAsync(scenario.OrderId);
        await fulfilment.RetrySubmissionAsync(scenario.OrderId);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.FulfilmentFailed);
        afterFirst.Count.ShouldBe(2);
        (await GetStatusNotesAsync(scenario.InvoiceId)).ShouldBe(afterFirst);

        await fulfilment.RetrySubmissionAsync(scenario.OrderId);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
        (await GetStatusNotesAsync(scenario.InvoiceId)).Except(afterFirst).ShouldHaveSingleItem()
            .ShouldStartWith("Order status changed from FulfilmentFailed to Processing");
    }

    [Fact]
    public async Task UnpaidCheckoutExpires_AnnouncedOnceAndCancelledAtTheProvider()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await _fixture.DbContext.Invoices.ExecuteUpdateAsync(s => s
            .SetProperty(i => i.BasketId, Guid.NewGuid())
            .SetProperty(i => i.DateCreated, DateTime.UtcNow.AddDays(-5)));
        await SubscribeAsync();
        var expiration = _fixture.GetService<IUnpaidInvoiceExpirationService>();
        var provider = SetUpCancellingProvider();

        (await expiration.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(1);
        (await expiration.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(0);

        await AssertSilentForTheCustomerAsync(scenario.InvoiceId, "Processing to Cancelled: Expired unpaid checkout invoice");
        provider.Verify(p => p.CancelOrderAsync(ShipBobOrderScenario.Reference, It.IsAny<CancellationToken>()), Times.Once);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 4));
    }

    /// <summary>
    /// With just enough stock the earlier attempt is replaced before the new order is made, otherwise together with it.
    /// </summary>
    [Theory]
    [InlineData(50)]
    [InlineData(2)]
    public async Task CheckoutTriedAgain_ReplacedOrderIsAnnouncedOnce(int stock)
    {
        var (basket, session) = await SeedCheckoutAsync(stock);
        await SubscribeAsync();
        var invoices = _fixture.GetService<IInvoiceService>();
        var first = (await invoices.CreateOrderFromBasketAsync(basket, session)).ResultObject.ShouldNotBeNull();
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await _fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var second = (await invoices.CreateOrderFromBasketAsync(basket, session)).ResultObject.ShouldNotBeNull();

        await AssertSilentForTheCustomerAsync(first.Id, "ReadyToFulfill to Cancelled: Replaced by a newer checkout attempt");
        (await GetStatusNotesAsync(second.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ImportedOrderShippedInTheSourceStore_AnnouncedOnceAndHeldDigitalItemGetsItsLink()
    {
        var invoiceId = await CreateImportedOrderAsync("RS-9", OrderStatus.OnHold, isDigital: true);
        await SubscribeAsync();
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(0);

        await ReimportAsync("RS-9", "fulfilled");
        await ReimportAsync("RS-9", "fulfilled");

        await AssertSilentForTheCustomerAsync(invoiceId, "OnHold to Completed: Updated from the source store");
        (await _fixture.DbContext.DownloadLinks.CountAsync()).ShouldBe(1);
        // The same as when staff release the hold: the customer gets the email with the links, and only that one.
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe([Constants.EmailTopics.DigitalProductDelivered]);
    }

    [Fact]
    public async Task ImportedBackorderGetsStockInTheSourceStore_IsNotAnnouncedSoItIsNotSentToThisStoresProvider()
    {
        var invoiceId = await CreateImportedOrderAsync("RS-10", OrderStatus.AwaitingStock, isDigital: false);

        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == invoiceId)).Status.ShouldBe(OrderStatus.AwaitingStock);

        await ReimportAsync("RS-10", "unfulfilled");

        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.InvoiceId == invoiceId)).Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await GetStatusNotesAsync(invoiceId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProviderCancelsTheOrder_IsNotAskedToCancelItAgain()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        var provider = SetUpCancellingProvider();

        await scenario.ReportStatusAsync(OrderStatus.Cancelled);

        (await GetStatusNotesAsync(scenario.InvoiceId)).ShouldBe(["Order status changed from Processing to Cancelled"]);
        provider.Verify(p => p.CancelOrderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StatusChangedByStaff_StillEmailsTheCustomer()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();

        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = scenario.OrderId,
            NewStatus = OrderStatus.OnHold
        })).ResultObject.ShouldBeTrue();

        (await GetStatusNotesAsync(scenario.InvoiceId)).Count.ShouldBe(1);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe([Constants.EmailTopics.OrderStatusChanged]);
    }

    [Fact]
    public async Task StatusReportedByTheProvider_StillEmailsTheCustomer()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();

        await scenario.ReportStatusAsync(OrderStatus.Shipped);
        await scenario.ReportStatusAsync(OrderStatus.Shipped);

        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe([Constants.EmailTopics.OrderStatusChanged]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task CompletedOrder_AsksForAReviewOnlyWhenTheCustomerMayBeTold(bool suppress, int expected)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture, OrderStatus.Completed);
        var order = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == scenario.OrderId);

        await CreateReviewHandler().HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.Shipped, OrderStatus.Completed) { SuppressCustomerMessages = suppress },
            CancellationToken.None);

        (await _fixture.CreateDbContext().ReviewInvitations.CountAsync()).ShouldBe(expected);
    }

    private ReviewInvitationTriggerHandler CreateReviewHandler()
    {
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = true,
                EnableReviewInvitations = true,
                InvitationTrigger = ReviewInvitationTrigger.OrderDelivered
            }
        };
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);
        return new ReviewInvitationTriggerHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            settings.Object,
            _fixture.GetService<IReviewProviderManager>(),
            _fixture.GetService<ReviewFactory>(),
            _fixture.GetService<IMediaUrlResolver>(),
            NullLogger<ReviewInvitationTriggerHandler>.Instance);
    }

    /// <summary>
    /// An order that still has to be sent to a provider, which gives these answers one by one.
    /// </summary>
    private async Task<ShipBobOrderScenario> CreateUnsentAsync(params FulfilmentOrderResult[] answers)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture, OrderStatus.ReadyToFulfill);
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s
            .SetProperty(o => o.FulfilmentProviderConfigurationId, (Guid?)null)
            .SetProperty(o => o.FulfilmentProviderReference, (string?)null));
        await _fixture.DbContext.Warehouses.ExecuteUpdateAsync(s =>
            s.SetProperty(w => w.FulfilmentProviderConfigurationId, scenario.ConfigurationId));
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderSubmission = true
        });
        var remaining = new Queue<FulfilmentOrderResult>(answers);
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(remaining.Dequeue);
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(scenario.ConfigurationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, new FulfilmentProviderConfiguration
            {
                Id = scenario.ConfigurationId,
                ProviderKey = "shipbob",
                IsEnabled = true
            }));
        return scenario;
    }

    private Mock<IFulfilmentProvider> SetUpCancellingProvider()
    {
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsOrderCancellation = true
        });
        provider.Setup(p => p.CancelOrderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FulfilmentCancelResult.Succeeded());
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, new FulfilmentProviderConfiguration
            {
                Id = Guid.NewGuid(),
                ProviderKey = "shipbob",
                IsEnabled = true
            }));
        return provider;
    }

    /// <summary>
    /// A store with a status email, shipment emails, a digital delivery email and a status webhook.
    /// </summary>
    private async Task SubscribeAsync()
    {
        foreach (var topic in new[]
                 {
                     Constants.EmailTopics.OrderStatusChanged,
                     Constants.EmailTopics.ShipmentCreated,
                     Constants.EmailTopics.ShipmentShipped,
                     Constants.EmailTopics.ShipmentDelivered,
                     Constants.EmailTopics.DigitalProductDelivered
                 })
        {
            _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = topic,
                Topic = topic,
                Enabled = true,
                TemplatePath = "TestTemplate.cshtml",
                ToExpression = "buyer@example.com",
                SubjectExpression = "Subject"
            });
        }

        _fixture.DbContext.WebhookSubscriptions.Add(new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            Name = "Status",
            Topic = Constants.WebhookTopics.OrderStatusChanged,
            TargetUrl = "https://example.com/webhook",
            Secret = "test-secret",
            IsActive = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task AssertSilentForTheCustomerAsync(Guid invoiceId, params string[] changes)
    {
        (await GetStatusNotesAsync(invoiceId)).ShouldBe(changes.Select(c => $"Order status changed from {c}").ToList());
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldNotContain(Constants.EmailTopics.OrderStatusChanged);
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).ShouldBe(
            Enumerable.Repeat(Constants.WebhookTopics.OrderStatusChanged, changes.Length));
    }

    private async Task<List<string>> GetStatusNotesAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
        return invoice.Notes
            .Select(n => n.Description ?? "")
            .Where(text => text.StartsWith("Order status changed", StringComparison.Ordinal))
            .ToList();
    }

    private async Task<List<string>> GetQueuedAsync(OutboundDeliveryType type)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().Where(d => d.DeliveryType == type).Select(d => d.Topic).ToListAsync();
    }

    private async Task<(Basket Basket, CheckoutSession Session)> SeedCheckoutAsync(int stock)
    {
        const string email = "again@example.com";
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Item", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Item", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: true);
        await builder.SaveChangesAsync();

        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 2), "GB");
        await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var init = (await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = email
        })).ResultObject.ShouldNotBeNull();
        _fixture.DbContext.ChangeTracker.Clear();
        return (init.Basket, new CheckoutSession
        {
            BasketId = init.Basket.Id,
            BillingAddress = init.Basket.BillingAddress,
            ShippingAddress = init.Basket.ShippingAddress,
            SelectedShippingOptions = init.GroupingResult.Groups.ToDictionary(
                g => g.GroupId, g => g.AvailableShippingOptions.First().SelectionKey)
        });
    }

    private async Task<Guid> CreateImportedOrderAsync(string number, OrderStatus status, bool isDigital)
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("Imported", taxGroup);
        if (isDigital)
        {
            root.IsDigitalProduct = true;
            root.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
            root.SetDigitalFileIds([Guid.NewGuid().ToString()]);
        }

        var product = builder.CreateProduct("Imported Variant", root, price: 5m);
        var invoice = builder.CreateInvoice(customer: builder.CreateCustomer(email: "import@example.com"), total: 5m);
        (invoice.SubTotal, invoice.Tax, invoice.InvoiceNumber) = (5m, 0m, number);
        // Every import writes its adapter. It tells that the order came from another store.
        invoice.Source = new InvoiceSource { Type = Constants.InvoiceSources.Import, SourceName = "shopify-csv" };
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.CreateProductWarehouse(product, warehouse, stock: 0, reservedStock: 1, trackStock: !isDigital);
        var order = builder.CreateOrder(invoice, warehouse, status: status);
        builder.CreateLineItem(order, product: product, name: "Imported", quantity: 1, amount: 5m)
            .ExtendedData[Constants.ExtendedDataKeys.IsDigital] = isDigital;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{number}",
            Amount = invoice.Total
        })).Success.ShouldBeTrue();
        await _fixture.DbContext.DownloadLinks.ExecuteDeleteAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice.Id;
    }

    private async Task ReimportAsync(string number, string fulfillmentStatus)
    {
        var fulfilledAt = fulfillmentStatus == "fulfilled" ? "2026-01-12T15:30:00Z" : "";
        var csv =
            "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Currency,Subtotal,Shipping,Taxes,Total," +
            "Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku\n" +
            $"{number},import@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:00:05Z,{fulfillmentStatus},{fulfilledAt},GBP,5.00,0.00,0.00,5.00," +
            "1,Digital,5.00,DIG\n";
        var sync = _fixture.GetService<IDataSyncService>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = (await sync.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "orders.csv"
        })).ResultObject.ShouldNotBeNull();
        session.EntityType.ShouldBe(DataSyncEntityType.Orders);
        var commit = await sync.CommitSessionAsync(session.Id, null, "Test");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)));
        await sync.TryProcessNextQueuedRunAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
