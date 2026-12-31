using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Handlers;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// When a parcel that ShipBob reports is news for the customer, and when it is not: an old order is read for the first
/// time after an upgrade, or a parcel is cancelled. Webhooks hear about every parcel either way.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobCustomerMessageTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] ShipmentEmails = [Constants.EmailTopics.ShipmentCreated, Constants.EmailTopics.ShipmentShipped];
    private static readonly object PlainParcel = Parcel(1, "Completed", [("SKU-A", 3)], trackingNumber: "T1");
    private static readonly object SentParcel = Parcel(2, "Completed", [("SKU-B", 2)], trackingNumber: "T2");
    private static readonly object CancelledParcel = Parcel(2, "Cancelled", [("SKU-B", 2)]);
    private static readonly object NewParcel = Parcel(3, "Completed", [("SKU-B", 2)], trackingNumber: "T3");

    private readonly ServiceTestFixture _fixture;

    public ShipBobCustomerMessageTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public async Task OrderSentByAnEarlierVersion_ItsParcelsAreRecordedWithoutAnEmail(OrderStatus status)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(status);
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);

        await SendAsync(scenario, 1, 2, 1);
        await scenario.PollAsync();

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(status);
        order.Shipments!.Select(s => s.TrackingNumber).ShouldBe(["T1", "T2"], ignoreOrder: true);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).Count(topic => topic == Constants.WebhookTopics.ShipmentCreated).ShouldBe(2);
    }

    [Theory]
    [InlineData(OrderStatus.Shipped, false)]
    [InlineData(OrderStatus.Shipped, true)]
    [InlineData(OrderStatus.Completed, false)]
    [InlineData(OrderStatus.Completed, true)]
    public async Task OrderSentByAnEarlierVersion_ParcelsInSeparateEvents_SendNoEmail(OrderStatus status, bool secondFirst)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(status);
        await SubscribeAsync();

        foreach (var parcel in secondFirst ? new[] { "2", "1", "2" } : ["1", "2", "1"])
        {
            await scenario.ReportShipmentAsync(parcel, parcel == "1" ? ("SKU-A", 3) : ("SKU-B", 2));
            await scenario.ReportStatusAsync(status);
        }

        (await scenario.GetOrderAsync()).Shipments!.Count.ShouldBe(2);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
    }

    /// <summary>
    /// Control: it passes without the rules for silent parcels, and shows that they silence nothing here.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollingSendsANewOrderFirst_ParcelDetailsLater_SendOneShipmentEmail(bool inTwoParcels)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", inTwoParcels
            ? [PlainParcel, SentParcel]
            : [Parcel(1, "Completed", ShipBobOrderScenario.Ordered, trackingNumber: "T1")]);
        await scenario.PollAsync();
        await scenario.PollAsync();
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await GetShipmentEmailsAsync()).ShouldBeEmpty();

        await SendAsync(scenario, 1, 1);
        await scenario.PollAsync();
        await SendAsync(scenario, 1);

        (await GetShipmentEmailsAsync()).ShouldBe(
            inTwoParcels ? [.. ShipmentEmails, .. ShipmentEmails] : ShipmentEmails, ignoreOrder: true);
    }

    /// <summary>
    /// The parcel has arrived, so "on its way" would be wrong. The order did become Completed though, and that sends the
    /// status email: released versions send it from polling too.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Shipped, false)]
    [InlineData(OrderStatus.Shipped, true)]
    [InlineData(OrderStatus.Completed, false)]
    [InlineData(OrderStatus.Completed, true)]
    public async Task DeliveredParcelOfAnOrderAlreadySent_OnlyARealCompletionIsEmailed(OrderStatus status, bool byEarlierVersion)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await (byEarlierVersion ? scenario.SendByEarlierVersionAsync(status) : scenario.ReportStatusAsync(status));
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", Parcel(1, "Completed", ShipBobOrderScenario.Ordered, 203, "Delivered"));

        (await scenario.SendEventAsync("order.shipment.delivered", 1)).ShouldBe(200);
        (await scenario.SendEventAsync("order.shipment.delivered", 1)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Completed);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(
            status == OrderStatus.Shipped ? [Constants.EmailTopics.OrderStatusChanged] : []);
    }

    /// <summary>
    /// The customer has the parcel, so "on its way" is wrong, whatever Merchello knew before.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Processing, false)]
    [InlineData(OrderStatus.OnHold, false)]
    [InlineData(OrderStatus.Processing, true)]
    public async Task ParcelFirstHeardOfWhenDelivered_SendsNoShipmentEmail(OrderStatus status, bool otherParcelIsKnown)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture, status);
        await SubscribeAsync();
        if (otherParcelIsKnown)
        {
            SetOrder(scenario, "PartiallyFulfilled", PlainParcel, Parcel(2, "Processing", [("SKU-B", 2)]));
            await SendAsync(scenario, 1);
        }

        SetOrder(scenario, "Fulfilled", PlainParcel, Parcel(2, "Completed", [("SKU-B", 2)], 203, "Delivered"));
        if (!otherParcelIsKnown)
        {
            SetOrder(scenario, "Fulfilled",
                Parcel(1, "Completed", [("SKU-A", 3)], 203, "Delivered"), Parcel(2, "Completed", [("SKU-B", 2)], 203, "Delivered"));
        }

        await SendAsync(scenario, 2, 1, 2);

        (await scenario.GetOrderAsync()).Shipments!.Count.ShouldBe(2);
        (await GetShipmentEmailsAsync()).ShouldBe(otherParcelIsKnown ? ShipmentEmails : [], ignoreOrder: true);
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).Count(topic => topic == Constants.WebhookTopics.ShipmentCreated).ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementIsDeliveredWhenFirstReported_SendsNoShipmentEmail(bool inTheSameEvent)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await SendAsync(scenario, 1);
        await SubscribeAsync();
        if (!inTheSameEvent)
        {
            SetOrder(scenario, "PartiallyFulfilled", PlainParcel, CancelledParcel);
            await SendAsync(scenario, 2);
        }

        SetOrder(scenario, "Fulfilled", PlainParcel, CancelledParcel, Parcel(3, "Completed", [("SKU-B", 2)], 203, "Delivered"));
        await SendAsync(scenario, 3);

        (await GetShipmentEmailsAsync()).ShouldBeEmpty();
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    /// <summary>
    /// The order was open at the upgrade and nothing about it was reported since, so only the change itself can show that
    /// this version knew it before it was sent.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public async Task StaffMarkAnOpenOrderAsSentBeforeTheFirstReport_ItsParcelIsAnnounced(OrderStatus status)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SetStatusByStaffAsync(scenario, status);
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", Parcel(1, "Completed", ShipBobOrderScenario.Ordered));

        await SendAsync(scenario, 1, 1);

        (await GetShipmentEmailsAsync()).ShouldBe(ShipmentEmails, ignoreOrder: true);
    }

    /// <summary>
    /// Bulk actions, imports, the API and automations all save the order through the same context.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Processing, false, OrderStatus.Shipped, true)]
    [InlineData(OrderStatus.PartiallyShipped, false, OrderStatus.Completed, true)]
    [InlineData(OrderStatus.OnHold, false, OrderStatus.Completed, true)]
    [InlineData(OrderStatus.OnHold, true, OrderStatus.Shipped, false)]
    [InlineData(OrderStatus.Shipped, true, OrderStatus.Completed, false)]
    [InlineData(OrderStatus.Processing, false, OrderStatus.Cancelled, false)]
    public async Task OrderIsMarkedOnlyWhenThisVersionSendsIt(OrderStatus before, bool hasShippedDate, OrderStatus after, bool expected)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture, before);
        if (hasShippedDate)
        {
            await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.ShippedDate, DateTime.UtcNow));
        }

        var order = await _fixture.DbContext.Orders.SingleAsync(o => o.Id == scenario.OrderId);
        order.Status = after;
        order.ShippedDate = DateTime.UtcNow;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await scenario.GetOrderAsync()).ExtendedData.ContainsKey("Fulfilment:SeenBeforeSent").ShouldBe(expected);
    }

    /// <summary>
    /// A hold does not make an old order new.
    /// </summary>
    [Fact]
    public async Task OrderSentByAnEarlierVersion_PutOnHoldByStaff_StaysSilent()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(OrderStatus.Shipped);
        await SetStatusByStaffAsync(scenario, OrderStatus.OnHold);
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);

        await scenario.PollAsync();
        await SendAsync(scenario, 1, 2);

        (await scenario.GetOrderAsync()).Shipments!.Count.ShouldBe(2);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
    }

    /// <summary>
    /// The first parcel is taken for everything, so nobody can tell whether the second one is new. Silence is the ruling.
    /// </summary>
    [Fact]
    public async Task OrderSentByAnEarlierVersion_ProviderNamesNoItems_SecondParcelSendsNoEmail()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(OrderStatus.Shipped);
        await SubscribeAsync();

        await scenario.ReportShipmentAsync("1");
        await scenario.ReportShipmentAsync("2");
        await scenario.ReportShipmentAsync("2");

        (await scenario.GetOrderAsync()).Shipments!.Count.ShouldBe(2);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
    }

    /// <summary>
    /// New tracking is news, also when the parcel it replaces was recorded silently.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public async Task OrderSentByAnEarlierVersion_RecordedParcelIsReplaced_SendsTheShipmentEmails(OrderStatus status)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(status);
        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await SendAsync(scenario, 1);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();

        SetOrder(scenario, "Fulfilled", PlainParcel, CancelledParcel, NewParcel);
        await SendAsync(scenario, 3, 2);

        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(ShipmentEmails, ignoreOrder: true);
    }

    /// <summary>
    /// The mirror of a cancellation that comes first: ShipBob names the new parcel while the old one still counts.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Shipped, false)]
    [InlineData(OrderStatus.Shipped, true)]
    [InlineData(OrderStatus.Completed, false)]
    [InlineData(OrderStatus.Completed, true)]
    public async Task ReplacementReportedBeforeTheCancellation_IsNewsOnce(OrderStatus status, bool byEarlierVersion)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        if (byEarlierVersion)
        {
            await scenario.SendByEarlierVersionAsync(status);
        }

        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await SendAsync(scenario, 1);
        await scenario.ReportStatusAsync(status);
        await SubscribeAsync();

        SetOrder(scenario, "Fulfilled", NewParcel, PlainParcel, SentParcel);
        await SendAsync(scenario, 3, 3);
        await scenario.PollAsync();
        SetOrder(scenario, "Fulfilled", PlainParcel, CancelledParcel, NewParcel);
        await SendAsync(scenario, 2, 3, 2);
        await scenario.PollAsync();

        (await scenario.GetOrderAsync()).Status.ShouldBe(status);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(ShipmentEmails, ignoreOrder: true);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    /// <summary>
    /// Control: it passes without the rules for silent parcels, and shows that they silence nothing here.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewOrderInTwoParcels_EachParcelIsAnnouncedOnce(bool oneAfterTheOther)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SubscribeAsync();
        if (oneAfterTheOther)
        {
            SetOrder(scenario, "PartiallyFulfilled", PlainParcel, Parcel(2, "Processing", [("SKU-B", 2)]));
            await SendAsync(scenario, 1, 1);
            await scenario.PollAsync();
            (await GetShipmentEmailsAsync()).ShouldBe(ShipmentEmails, ignoreOrder: true);
        }

        SetOrder(scenario, "Fulfilled", SentParcel, PlainParcel);
        await SendAsync(scenario, 2, 1, 2);
        await scenario.PollAsync();

        (await GetShipmentEmailsAsync()).ShouldBe([.. ShipmentEmails, .. ShipmentEmails], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReplacementInTheSameEvent_IsNewsOnlyWhenTheCancelledParcelWasRecorded(bool wasRecorded, bool newParcelFirst)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        if (wasRecorded)
        {
            SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
            await SendAsync(scenario, 1);
        }
        else
        {
            await scenario.SendByEarlierVersionAsync(OrderStatus.Shipped);
        }

        await SubscribeAsync();
        SetOrder(scenario, "Fulfilled", newParcelFirst
            ? [NewParcel, CancelledParcel, PlainParcel]
            : [PlainParcel, CancelledParcel, NewParcel]);

        await SendAsync(scenario, 3, 2, 3);
        await scenario.PollAsync();

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(wasRecorded ? ShipmentEmails : [], ignoreOrder: true);
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).ShouldContain(Constants.WebhookTopics.ShipmentCreated);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OldOrderWithAnUnrecordedCancelledParcel_StaysShippedAndTheCustomerHearsNothing(bool pollFirst, bool cancelledFirst)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture, OrderStatus.Shipped);
        await SubscribeAsync();
        SetOrder(scenario, "PartiallyFulfilled", cancelledFirst ? [CancelledParcel, PlainParcel] : [PlainParcel, CancelledParcel]);

        if (pollFirst)
        {
            await scenario.PollAsync();
        }

        await SendAsync(scenario, 2, 1);
        await scenario.PollAsync();

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Shipped);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("parcel 2 was cancelled");
        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).ShouldNotContain(Constants.WebhookTopics.OrderStatusChanged);
    }

    /// <summary>
    /// The replacement in a later event gets the same messages as in the same one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedParcelCancelledThenReplaced_CustomerHearsOnlyOfTheNewParcel(bool wasCompleted)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await SendAsync(scenario, 1);
        if (wasCompleted)
        {
            await scenario.ReportStatusAsync(OrderStatus.Completed);
        }

        await SubscribeAsync();
        SetOrder(scenario, "PartiallyFulfilled", PlainParcel, CancelledParcel);
        await SendAsync(scenario, 2, 2);
        await scenario.PollAsync();

        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBeEmpty();
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).ShouldContain(Constants.WebhookTopics.ShipmentStatusChanged);

        SetOrder(scenario, "Fulfilled", PlainParcel, CancelledParcel, NewParcel);
        await SendAsync(scenario, 3, 3);

        (await GetQueuedAsync(OutboundDeliveryType.Email)).ShouldBe(ShipmentEmails, ignoreOrder: true);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ShipmentNotifications_ReachTheCustomerOnlyWithoutTheMark(bool suppress, int expected)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        await SubscribeAsync();
        var shipment = await _fixture.DbContext.Shipments.AsNoTracking().SingleAsync();
        var created = new ShipmentCreatedNotification(shipment) { SuppressCustomerMessages = suppress };
        var delivered = new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Shipped, ShipmentStatus.Delivered)
        {
            SuppressCustomerMessages = suppress
        };

        var publisher = _fixture.GetService<Core.Notifications.Interfaces.IMerchelloNotificationPublisher>();
        await publisher.PublishAsync(created);
        await publisher.PublishAsync(delivered);

        var emails = await GetQueuedAsync(OutboundDeliveryType.Email);
        emails.Count(topic => topic == Constants.EmailTopics.ShipmentCreated).ShouldBe(expected);
        emails.Count(topic => topic == Constants.EmailTopics.ShipmentDelivered).ShouldBe(expected);
        (await GetQueuedAsync(OutboundDeliveryType.Webhook)).ShouldBe(
            [Constants.WebhookTopics.ShipmentCreated, Constants.WebhookTopics.ShipmentStatusChanged], ignoreOrder: true);

        await CreateReviewHandler(ReviewInvitationTrigger.ShipmentCreated).HandleAsync(created, CancellationToken.None);
        (await CountInvitationsAsync()).ShouldBe(expected);
        await _fixture.DbContext.ReviewInvitations.ExecuteDeleteAsync();
        await CreateReviewHandler(ReviewInvitationTrigger.OrderDelivered).HandleAsync(delivered, CancellationToken.None);
        (await CountInvitationsAsync()).ShouldBe(expected);
    }

    private async Task SetStatusByStaffAsync(ShipBobOrderScenario scenario, OrderStatus status)
    {
        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = scenario.OrderId,
            NewStatus = status
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<int> CountInvitationsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ReviewInvitations.CountAsync();
    }

    private ReviewInvitationTriggerHandler CreateReviewHandler(ReviewInvitationTrigger trigger)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings
        {
            Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = true,
                EnableReviewInvitations = true,
                InvitationTrigger = trigger
            }
        });
        return new ReviewInvitationTriggerHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            settings.Object,
            _fixture.GetService<IReviewProviderManager>(),
            _fixture.GetService<ReviewFactory>(),
            _fixture.GetService<IMediaUrlResolver>(),
            NullLogger<ReviewInvitationTriggerHandler>.Instance);
    }

    private static async Task SendAsync(ShipBobOrderScenario scenario, params int[] parcelIds)
    {
        foreach (var parcelId in parcelIds)
        {
            (await scenario.SendEventAsync("order.shipped", parcelId)).ShouldBe(200);
        }
    }

    private static void SetOrder(ShipBobOrderScenario scenario, string status, params object[] parcels) =>
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, status, ShipBobOrderScenario.Ordered, parcels);

    /// <summary>
    /// The shipment emails. An order that is sent in full also gets the status email it always got from the provider.
    /// </summary>
    private async Task<List<string>> GetShipmentEmailsAsync() =>
        (await GetQueuedAsync(OutboundDeliveryType.Email)).Where(topic => topic != Constants.EmailTopics.OrderStatusChanged).ToList();

    private async Task<List<string>> GetQueuedAsync(OutboundDeliveryType type)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().Where(d => d.DeliveryType == type).Select(d => d.Topic).ToListAsync();
    }

    private async Task SubscribeAsync()
    {
        foreach (var topic in new[]
                 {
                     Constants.EmailTopics.OrderStatusChanged,
                     Constants.EmailTopics.ShipmentCreated,
                     Constants.EmailTopics.ShipmentShipped,
                     Constants.EmailTopics.ShipmentDelivered,
                     Constants.EmailTopics.ShipmentCancelled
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

        foreach (var topic in new[]
                 {
                     Constants.WebhookTopics.OrderStatusChanged,
                     Constants.WebhookTopics.ShipmentCreated,
                     Constants.WebhookTopics.ShipmentStatusChanged
                 })
        {
            _fixture.DbContext.WebhookSubscriptions.Add(new WebhookSubscription
            {
                Id = Guid.NewGuid(),
                Name = topic,
                Topic = topic,
                TargetUrl = "https://example.com/webhook",
                Secret = "test-secret",
                IsActive = true
            });
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
