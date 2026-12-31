using System.Net;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using IWebhookService = Merchello.Core.Webhooks.Services.Interfaces.IWebhookService;

namespace Merchello.Tests.Protocols;

/// <summary>
/// UCP order events are stored first and sent within the time limit of the request, or later by the background job:
/// once, in order, and signed again for every attempt.
/// </summary>
[Collection("Integration Tests")]
public class UcpWebhookDeliveryTests
{
    // A public address, so that no name lookup is needed.
    private const string AgentUrl = "https://93.184.216.34/ucp/orders";

    /// <summary>The error of an event that waited too long for the other events of its order. It is not stored then.</summary>
    private const int EventsOfOrderAreLocked = 51000;

    private readonly ServiceTestFixture _fixture;
    private readonly IUcpWebhookDeliveryService _service;
    private readonly MockHttpMessageHandler _agent;
    private readonly Invoice _invoice = new() { Id = Guid.NewGuid() };

    public UcpWebhookDeliveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _service = _fixture.GetService<IUcpWebhookDeliveryService>();
        _agent = _fixture.GetService<MockHttpMessageHandler>();
        _agent.Reset();

        // One test sends more than one request of a shop does, and on a busy computer five seconds can be too short for that.
        _fixture.MockHttpContext.SetDeliveryLimit(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task SlowAgent_DoesNotHoldUpTheRequest_AndGetsTheEventOnce()
    {
        var limit = _fixture.MockHttpContext.SetDeliveryLimit(TimeSpan.FromMilliseconds(300));
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.CustomResponder = (_, ct) => answer.Task.WaitAsync(ct);

        // The agent answers only at the end. A request that waits for the answer would therefore find a failed attempt.
        var firstId = await QueueAsync("order.processing");
        limit.IsSpent.ShouldBeTrue();
        var secondId = await QueueAsync("order.shipped");

        // The job runs while the first event is still on its way.
        await _service.ProcessPendingAsync();
        (await GetAsync(firstId)).Status.ShouldBe(OutboundDeliveryStatus.Sending);
        (await GetAsync(secondId)).Status.ShouldBe(OutboundDeliveryStatus.Pending);

        answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
        await WaitForAsync(firstId, OutboundDeliveryStatus.Succeeded);
        await _service.ProcessPendingAsync();

        SentEventIds().ShouldBe([firstId.ToString(), secondId.ToString()]);
        (await GetAsync(secondId)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task Retry_KeepsTheEventId_AndSignsAgain()
    {
        _agent.ResponseStatusCode = HttpStatusCode.InternalServerError;
        var id = await QueueAsync("order.shipped");
        var failed = await GetAsync(id);
        failed.Status.ShouldBe(OutboundDeliveryStatus.Retrying);
        failed.RequestHeaders.ShouldBeNull();
        failed.ExtendedData.ShouldBeEmpty();

        await Task.Delay(TimeSpan.FromMilliseconds(1_100));
        _agent.ResponseStatusCode = HttpStatusCode.OK;
        await MakeDueAsync();
        await _service.ProcessPendingAsync();

        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        SentEventIds().ShouldBe([id.ToString(), id.ToString()]);
        _agent.CapturedRequestBodies[1].ShouldBe(_agent.CapturedRequestBodies[0]);
        SentHeaders(ProtocolHeaders.WebhookTimestamp).Distinct().Count().ShouldBe(2);
        SentHeaders(ProtocolHeaders.Signature).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task LaterEvent_WaitsForAnEarlierOneOfTheSameOrder()
    {
        _agent.ResponseStatusCode = HttpStatusCode.ServiceUnavailable;
        var firstId = await QueueAsync("order.processing");
        var secondId = await QueueAsync("order.shipped");
        _agent.ReceivedRequests.Count.ShouldBe(1);

        _agent.ResponseStatusCode = HttpStatusCode.OK;
        await _service.ProcessPendingAsync();
        (await GetAsync(secondId)).Status.ShouldBe(OutboundDeliveryStatus.Pending);

        await MakeDueAsync();
        await _service.ProcessPendingAsync();

        SentEventIds().ShouldBe([firstId.ToString(), firstId.ToString(), secondId.ToString()]);
    }

    [Fact]
    public async Task EventOfAnotherOrder_DoesNotWait()
    {
        _agent.ResponseStatusCode = HttpStatusCode.ServiceUnavailable;
        await QueueAsync("order.processing");
        _agent.ResponseStatusCode = HttpStatusCode.OK;

        var otherId = await QueueAsync("order.processing", new Invoice { Id = Guid.NewGuid() });

        (await GetAsync(otherId)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task EventThatKeepsFailing_GivesWayToALaterOne()
    {
        // The fixture allows three attempts, so there an event is given up after three anyway. Shops have five.
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var service = ActivatorUtilities.CreateInstance<UcpWebhookDeliveryService>(
            _fixture.ServiceProvider, Options.Create(new WebhookSettings()), publisher);
        _agent.ResponseStatusCode = HttpStatusCode.InternalServerError;
        var firstId = await QueueAsync("order.processing");
        var secondId = await QueueAsync("order.shipped");
        for (var attempt = 2; attempt <= 3; attempt++)
        {
            await MakeDueAsync();
            await service.DeliverAsync(firstId);
        }

        (await GetAsync(firstId)).Status.ShouldBe(OutboundDeliveryStatus.Retrying);
        publisher.Published.ShouldBeEmpty();
        _agent.ResponseStatusCode = HttpStatusCode.OK;
        await service.ProcessPendingAsync();

        (await GetAsync(firstId)).Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        (await GetAsync(secondId)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        publisher.Published.OfType<ProtocolWebhookSentNotification>().Select(n => (n.EventType, n.Success))
            .ShouldBe([("order.processing", false), ("order.shipped", true)]);
    }

    [Fact]
    public async Task NewEvent_AfterAnOutage_DoesNotWaitForAnOldOne()
    {
        var old = CreateRow(DateTime.UtcNow.AddMinutes(-25));
        old.Status = OutboundDeliveryStatus.Retrying;
        old.AttemptNumber = 4;
        old.NextRetryUtc = DateTime.UtcNow.AddMinutes(59);
        await SaveAsync(old);

        var id = await QueueAsync("order.shipped");

        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        (await GetAsync(old.Id)).Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        SentEventIds().ShouldBe([id.ToString()]);
    }

    [Fact]
    public async Task NewestEvent_FromAServerWhoseClockIsBehind_IsStillSent()
    {
        var earlier = CreateRow(DateTime.UtcNow.AddMinutes(2));
        earlier.Status = OutboundDeliveryStatus.Succeeded;
        await SaveAsync(earlier);

        var id = await QueueAsync("order.shipped");

        var stored = await GetAsync(id);
        stored.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        stored.DateCreated.ShouldBeGreaterThan(earlier.DateCreated);
    }

    [Fact]
    public async Task EventsStoredAtTheSameMoment_AreSentInTheirStoredOrder()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        await builder.SaveChangesAsync();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>();
            var id = Guid.NewGuid();
            (await Eventually.IsTrueAsync(async () =>
            {
                try
                {
                    (await service.QueueAsync(id, invoice, "order.updated", AgentUrl, "{}")).ShouldBeTrue();
                    return true;
                }
                catch (SqlException ex) when (ex.Number == EventsOfOrderAreLocked)
                {
                    // On a busy computer the events before this one can take longer than the five seconds an event waits.
                    return false;
                }
            })).ShouldBeTrue();
        })));
        await _service.ProcessPendingAsync();

        await using var db = _fixture.CreateDbContext();
        var rows = await db.OutboundDeliveries.AsNoTracking().OrderBy(d => d.DateCreated).ToListAsync();
        rows.Count.ShouldBe(8);
        rows.Select(r => r.DateCreated).Distinct().Count().ShouldBe(8);
        rows.ShouldAllBe(r => r.Status == OutboundDeliveryStatus.Succeeded);
        SentEventIds().ShouldBe(rows.Select(r => r.Id.ToString()));
    }

    [Fact]
    public async Task EventWithAnOlderReadOfTheOrder_IsNotStored()
    {
        var position = await _service.GetPositionAsync(_invoice.Id);
        await QueueAsync("order.shipped");

        var id = Guid.NewGuid();
        (await _service.QueueAsync(id, _invoice, "order.processing", AgentUrl, "{}", position)).ShouldBeFalse();
        (await _service.QueueAsync(id, _invoice, "order.processing", AgentUrl, "{}", await _service.GetPositionAsync(_invoice.Id))).ShouldBeTrue();
        _agent.ReceivedRequests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task EventStoredByATryThatReportedAnError_IsNotStoredAgain()
    {
        var id = await QueueAsync("order.shipped");

        (await _service.QueueAsync(id, _invoice, "order.shipped", AgentUrl, "{}")).ShouldBeTrue();
        await _service.ProcessPendingAsync();

        SentEventIds().ShouldBe([id.ToString()]);
    }

    [Fact]
    public async Task DeadlockWhileSavingTheResult_DoesNotSendTheEventAgain()
    {
        var interceptor = new DeadlockOnDeliveryUpdate(() => _agent.ReceivedRequests.Count > 0);
        var service = ActivatorUtilities.CreateInstance<UcpWebhookDeliveryService>(
            _fixture.ServiceProvider, _fixture.CreateScopeProvider(interceptor));
        var row = CreateRow(DateTime.UtcNow);
        await SaveAsync(row);

        (await service.DeliverAsync(row.Id)).ShouldBeTrue();

        interceptor.Deadlocks.ShouldBe(1);
        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        _agent.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ErrorAfterTheEventIsStored_DoesNotReportItAsNotStored()
    {
        var request = new Mock<IHttpContextAccessor>();
        request.Setup(r => r.HttpContext).Throws(new InvalidOperationException("The request has ended"));
        var service = ActivatorUtilities.CreateInstance<UcpWebhookDeliveryService>(_fixture.ServiceProvider, request.Object);
        var id = Guid.NewGuid();

        (await service.QueueAsync(id, _invoice, "order.shipped", AgentUrl, """{"event":"order.shipped"}""")).ShouldBeTrue();
        await _service.ProcessPendingAsync();

        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        _agent.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task OldState_IsNotSentAfterANewerOne()
    {
        await QueueAsync("order.shipped");
        var old = CreateRow(DateTime.UtcNow.AddMinutes(-5));
        await SaveAsync(old);

        await _service.ProcessPendingAsync();

        (await GetAsync(old.Id)).Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        _agent.ReceivedRequests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://10.0.0.5/hook")]
    [InlineData("http://93.184.216.34/hook")]
    public async Task BackgroundAttempt_RefusesAnUnsafeUrl(string url)
    {
        var row = CreateRow(DateTime.UtcNow);
        row.TargetUrl = url;
        await SaveAsync(row);

        await _service.ProcessPendingAsync();

        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        _agent.ReceivedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoServers_SendAnEventOnce()
    {
        await SaveAsync([.. Enumerable.Range(0, 5).Select(i =>
        {
            var row = CreateRow(DateTime.UtcNow.AddSeconds(-10 + i));
            row.EntityId = Guid.NewGuid();
            return row;
        })]);

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>().ProcessPendingAsync();
        })));

        SentEventIds().Count.ShouldBe(5);
        SentEventIds().Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public async Task EventCutOffByAStop_IsSentLater()
    {
        var row = CreateRow(DateTime.UtcNow.AddHours(-1));
        row.Status = OutboundDeliveryStatus.Sending;
        row.AttemptNumber = 1;
        row.DateSent = DateTime.UtcNow.AddHours(-1);
        await SaveAsync(row);

        await _service.ProcessPendingAsync();

        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
    }

    [Fact]
    public async Task Job_SendsOnlyTheRowsOfItsStore()
    {
        var storeId = Guid.NewGuid();
        var row = CreateRow(DateTime.UtcNow);
        row.StoreId = storeId;
        await SaveAsync(row);
        var storeContext = _fixture.GetService<IStoreContext>();

        using (storeContext.BeginScope(Guid.NewGuid(), "other", isDefaultStore: false, isMultiStoreActive: true))
        {
            await _service.ProcessPendingAsync();
        }

        _agent.ReceivedRequests.ShouldBeEmpty();
        using (storeContext.BeginScope(storeId, "own", isDefaultStore: false, isMultiStoreActive: true))
        {
            await _service.ProcessPendingAsync();
        }

        _agent.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WebhookAndEmailServices_LeaveUcpRowsAlone()
    {
        var row = CreateRow(DateTime.UtcNow);
        await SaveAsync(row);
        var webhooks = _fixture.GetService<IWebhookService>();
        var emails = _fixture.GetService<IEmailService>();

        await webhooks.ProcessPendingRetriesAsync();
        await emails.ProcessPendingRetriesAsync();
        await webhooks.RetryDeliveryAsync(row.Id);

        (await emails.RetryDeliveryAsync(row.Id)).Success.ShouldBeFalse();
        (await webhooks.GetDeliveryAsync(row.Id)).ShouldBeNull();
        (await emails.GetDeliveryDetailAsync(row.Id)).ShouldBeNull();
        (await webhooks.GetStatsAsync()).TotalDeliveries.ShouldBe(0);
        (await webhooks.QueryDeliveriesAsync(new OutboundDeliveryQueryParameters { DeliveryType = OutboundDeliveryType.Webhook }))
            .TotalItems.ShouldBe(0);
        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Pending);
        _agent.ReceivedRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cleanup_RemovesOldFinishedEventsOnly()
    {
        var old = DateTime.UtcNow.AddDays(-60);
        var finished = CreateRow(old);
        finished.Status = OutboundDeliveryStatus.Succeeded;
        var waiting = CreateRow(old);
        await SaveAsync(finished, waiting);
        var job = new OutboundDeliveryJob(
            _fixture.GetService<IServiceScopeFactory>(),
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new WebhookSettings()),
            Options.Create(new EmailSettings()),
            Mock.Of<IRuntimeState>(),
            NullLogger<OutboundDeliveryJob>.Instance);

        await job.CleanupOldDeliveriesAsync(CancellationToken.None);

        await using var db = _fixture.CreateDbContext();
        (await db.OutboundDeliveries.Select(d => d.Id).ToListAsync()).ShouldBe([waiting.Id]);
    }

    [Fact]
    public async Task CustomerErasure_RemovesTheStoredOrder_AndStopsTheEvent()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("erase-me@example.com");
        var invoice = builder.CreateInvoice(customer: customer);
        await builder.SaveChangesAsync();
        var row = CreateRow(DateTime.UtcNow);
        row.EntityId = invoice.Id;
        row.RequestBody = """{"buyer":{"email":"erase-me@example.com"}}""";
        await SaveAsync(row);

        var result = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Test", ConfirmationEmail = "erase-me@example.com", AllowEraseWithOpenOrders = true });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        await _service.ProcessPendingAsync();
        var erased = await GetAsync(row.Id);
        erased.RequestBody.ShouldNotBeNull().ShouldNotContain("erase-me");
        erased.Status.ShouldBe(OutboundDeliveryStatus.Abandoned);
        _agent.ReceivedRequests.ShouldBeEmpty();
    }

    private async Task<Guid> QueueAsync(string eventType, Invoice? invoice = null)
    {
        var id = Guid.NewGuid();
        await _service.QueueAsync(id, invoice ?? _invoice, eventType, AgentUrl, $$"""{"event":"{{eventType}}","event_id":"{{id}}"}""");
        return id;
    }

    private OutboundDelivery CreateRow(DateTime created) => new()
    {
        DeliveryType = OutboundDeliveryType.UcpWebhook,
        Topic = "order.processing",
        EntityType = "Invoice",
        EntityId = _invoice.Id,
        TargetUrl = AgentUrl,
        RequestBody = """{"event":"order.processing"}""",
        Status = OutboundDeliveryStatus.Pending,
        AttemptNumber = 0,
        DateCreated = created
    };

    private async Task SaveAsync(params OutboundDelivery[] rows)
    {
        await using var db = _fixture.CreateDbContext();
        db.OutboundDeliveries.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task MakeDueAsync()
    {
        await using var db = _fixture.CreateDbContext();
        await db.OutboundDeliveries
            .Where(d => d.Status == OutboundDeliveryStatus.Retrying)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextRetryUtc, DateTime.UtcNow.AddMinutes(-1)));
    }

    private async Task<OutboundDelivery> GetAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    private async Task WaitForAsync(Guid id, OutboundDeliveryStatus status)
    {
        await Eventually.IsTrueAsync(async () => (await GetAsync(id)).Status == status);
        (await GetAsync(id)).Status.ShouldBe(status);
    }

    private List<string> SentEventIds() => SentHeaders(ProtocolHeaders.WebhookId);

    private List<string> SentHeaders(string name) => [.. _agent.ReceivedRequests.Select(r => r.Headers.GetValues(name).Single())];
}
