using System.Diagnostics;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// Notifications that are published while another one is handled share its queue and its time limit.
/// </summary>
public class NestedNotificationDeliveryTests
{
    /// <summary>A handler that publishes other notifications: one queue, and the handlers after it do not wait.</summary>
    [Fact]
    public async Task NestedNotifications_ShareOneLimit_AndLaterHandlersRunFirst()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddScoped<INotificationAsyncHandler<Outer>, OuterHandler>();
        services.AddScoped<INotificationAsyncHandler<Outer>, LateHandler>();
        services.AddScoped<INotificationAsyncHandler<Inner>, InnerHandler>();
        services.AddSingleton<MerchelloNotificationPublisher>(sp => new MerchelloNotificationPublisher(
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<MerchelloNotificationPublisher>.Instance));
        await using var provider = services.BuildServiceProvider();

        var watch = Stopwatch.StartNew();
        await provider.GetRequiredService<MerchelloNotificationPublisher>().PublishAsync(new Outer());

        // Two limits after each other would need twice the time. The rest is for the start on a busy build server.
        watch.Elapsed.ShouldBeLessThan(InlineDeliveryBudget.DefaultLimit * 1.9);
        log.IndexOf("late handler").ShouldBeLessThan(log.IndexOf("send"));
        log.Count(l => l == "send").ShouldBe(1);
    }

    public class Outer : MerchelloNotification;

    public class Inner : MerchelloNotification;

    [NotificationHandlerPriority(100)]
    public class OuterHandler(MerchelloNotificationPublisher publisher) : INotificationAsyncHandler<Outer>
    {
        public async Task HandleAsync(Outer notification, CancellationToken ct)
        {
            for (var i = 0; i < 10; i++)
            {
                await publisher.PublishAsync(new Inner(), ct);
            }
        }
    }

    [NotificationHandlerPriority(3000)]
    public class LateHandler(List<string> log) : INotificationAsyncHandler<Outer>
    {
        public Task HandleAsync(Outer notification, CancellationToken ct)
        {
            lock (log) log.Add("late handler");
            return Task.CompletedTask;
        }
    }

    public class InnerHandler(List<string> log) : INotificationAsyncHandler<Inner>
    {
        public Task HandleAsync(Inner notification, CancellationToken ct) =>
            InlineDeliveryQueue.SendOrDeferAsync(
                [InlineDelivery.Create(OutboundDeliveryType.Email, Guid.NewGuid(), log, async l =>
                {
                    lock (l) l.Add("send");
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    return true;
                }, null, null, NullLogger.Instance)],
                InlineDeliveryBudget.ForCurrentRequest(null), ct);
    }
}
