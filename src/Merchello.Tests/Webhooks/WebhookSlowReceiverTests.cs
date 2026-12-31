using System.Net;
using Merchello.Core;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Webhooks;

/// <summary>
/// A receiver that answers late gets each event once, and never holds up the request for longer than its limit.
/// </summary>
[Collection("Integration Tests")]
public class WebhookSlowReceiverTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IWebhookService _service;
    private readonly MockHttpMessageHandler _receiver;
    private readonly TaskCompletionSource<HttpResponseMessage> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly InlineDeliveryBudget _limit;

    public WebhookSlowReceiverTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _service = _fixture.GetService<IWebhookService>();
        _receiver = _fixture.GetService<MockHttpMessageHandler>();
        _receiver.Reset();
        _limit = _fixture.MockHttpContext.SetDeliveryLimit(TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task LateAnswer_IsRecorded_AndTheEventIsSentOnce()
    {
        _receiver.CustomResponder = (_, ct) => _answer.Task.WaitAsync(ct);
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);

        // The receiver answers only after this. A request that waits for the answer would therefore find a failed attempt.
        var id = await _service.QueueDeliveryAsync(Constants.WebhookTopics.OrderCreated, new { number = 1 });
        _limit.IsSpent.ShouldBeTrue();
        await _service.ProcessPendingRetriesAsync();
        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Sending);

        _answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        await WaitForAsync(id, OutboundDeliveryStatus.Succeeded);
        await _service.ProcessPendingRetriesAsync();

        _receiver.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CancelledRequest_DoesNotLoseTheEvent()
    {
        _fixture.MockHttpContext.SetDeliveryLimit(TimeSpan.FromMinutes(5)); // So that only the cancellation ends the wait.
        _receiver.CustomResponder = (_, ct) => _answer.Task.WaitAsync(ct);
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        using var request = new CancellationTokenSource();

        var queueing = _service.QueueDeliveryAsync(Constants.WebhookTopics.OrderCreated, new { number = 1 }, ct: request.Token);
        (await Eventually.IsTrueAsync(() => Task.FromResult(_receiver.ReceivedRequests.Count == 1))).ShouldBeTrue();
        await request.CancelAsync();
        var id = await queueing;
        (await GetAsync(id)).Status.ShouldBe(OutboundDeliveryStatus.Sending);
        _answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });

        await WaitForAsync(id, OutboundDeliveryStatus.Succeeded);
        _receiver.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ManualRetry_DoesNotWaitForASlowReceiver()
    {
        _receiver.CustomResponder = (_, ct) => _answer.Task.WaitAsync(ct);
        var subscription = await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var row = new OutboundDelivery
        {
            ConfigurationId = subscription.Id,
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = subscription.TargetUrl,
            RequestBody = "{}",
            Status = OutboundDeliveryStatus.Abandoned,
            AttemptNumber = 5
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(row);
            await db.SaveChangesAsync();
        }

        await _service.RetryDeliveryAsync(row.Id);

        // Back while the receiver is still busy, because the limit was used up.
        _limit.IsSpent.ShouldBeTrue();
        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Sending);
        _answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        await WaitForAsync(row.Id, OutboundDeliveryStatus.Succeeded);
        _receiver.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ManualRetry_ThatNeverStarted_IsSentByTheJob()
    {
        var subscription = await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var row = new OutboundDelivery
        {
            ConfigurationId = subscription.Id,
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = subscription.TargetUrl,
            RequestBody = "{}",
            Status = OutboundDeliveryStatus.Abandoned,
            AttemptNumber = 5
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(row);
            await db.SaveChangesAsync();
        }

        // The request has already used its whole limit.
        await _limit.WaitAsync(Task.Delay(Timeout.Infinite), CancellationToken.None);
        await _service.RetryDeliveryAsync(row.Id);
        _receiver.ReceivedRequests.ShouldBeEmpty();

        await _service.ProcessPendingRetriesAsync();

        (await GetAsync(row.Id)).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        _receiver.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Limit_IsUsedUp_AfterWaitingForAllOfIt()
    {
        for (var i = 0; i < 100; i++)
        {
            var budget = new InlineDeliveryBudget(TimeSpan.FromMilliseconds(20));
            await budget.WaitAsync(Task.Delay(Timeout.Infinite), CancellationToken.None);
            budget.IsSpent.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, OutboundDeliveryStatus.Succeeded)]
    [InlineData(HttpStatusCode.InternalServerError, OutboundDeliveryStatus.Retrying)]
    public async Task DeadlockWhileSavingTheResult_DoesNotSendTheEventAgain(HttpStatusCode answer, OutboundDeliveryStatus expected)
    {
        _receiver.ResponseStatusCode = answer;
        var subscription = await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var row = new OutboundDelivery
        {
            ConfigurationId = subscription.Id,
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = subscription.TargetUrl,
            RequestBody = "{}",
            AttemptNumber = 0
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.OutboundDeliveries.Add(row);
            await db.SaveChangesAsync();
        }

        var interceptor = new DeadlockOnDeliveryUpdate(() => _receiver.ReceivedRequests.Count > 0);
        var service = ActivatorUtilities.CreateInstance<WebhookService>(_fixture.ServiceProvider, _fixture.CreateScopeProvider(interceptor));

        await service.DeliverAsync(row.Id);

        interceptor.Deadlocks.ShouldBe(1);
        (await GetAsync(row.Id)).Status.ShouldBe(expected);
        _receiver.ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LinkThatGivesAccess_IsSentButNotShownOrStoredReadable()
    {
        _fixture.MockHttpContext.SetDeliveryLimit(TimeSpan.FromMinutes(5)); // Both sends belong to the same request here.
        const string link = "https://shop.example.com/checkout/recover/token-xyz";
        var subscription = await SubscribeAsync(Constants.WebhookTopics.CheckoutAbandonedFirst);

        var id = await _service.QueueDeliveryAsync(Constants.WebhookTopics.CheckoutAbandonedFirst, new { recoveryLink = link, total = 5 });
        await WaitForAsync(id, OutboundDeliveryStatus.Succeeded);

        _receiver.CapturedRequestBodies.ShouldHaveSingleItem().ShouldContain(link);
        var shown = (await _service.GetDeliveryAsync(id))!.RequestBody.ShouldNotBeNull();
        shown.ShouldNotContain("token-xyz");
        shown.ShouldContain("\"recoveryLink\":\"[hidden]\"");
        shown.ShouldContain("\"total\":5");
        (await _service.GetRecentDeliveriesAsync(subscription.Id)).Single().RequestBody.ShouldNotBeNull().ShouldNotContain("token-xyz");

        await _service.RetryDeliveryAsync(id);
        await WaitForAsync(id, OutboundDeliveryStatus.Succeeded);
        _receiver.CapturedRequestBodies[1].ShouldBe(_receiver.CapturedRequestBodies[0]);
    }

    private async Task<WebhookSubscription> SubscribeAsync(string topic)
    {
        var subscription = new WebhookSubscription
        {
            Name = "Receiver",
            Topic = topic,
            TargetUrl = "https://receiver.example.com/hook",
            Secret = "secret",
            IsActive = true,
            TimeoutSeconds = 30
        };
        await using var db = _fixture.CreateDbContext();
        db.WebhookSubscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return subscription;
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
}
