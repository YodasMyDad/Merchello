using System.Collections.Concurrent;
using System.Data.Common;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.UpsellNotifications;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.BackgroundJobs;

/// <summary>
/// Jobs that change rows and then tell somebody. Each row is announced once: when two servers run the job at the same
/// moment, when a write loses a deadlock, and when one of the rows cannot be saved at all.
/// </summary>
[Collection("Integration Tests")]
public class JobsOnTwoServersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ConcurrentQueue<Guid> _announced = new();

    public JobsOnTwoServersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        fixture.ResetMocks();
    }

    [Theory]
    [InlineData("reminders")]
    [InlineData("overdue")]
    [InlineData("discounts")]
    [InlineData("upsells")]
    [InlineData("gift cards")]
    [InlineData("gift card warnings")]
    [InlineData("quotes")]
    public async Task TwoServersAtOnce_AnnounceEachRowOnce(string job)
    {
        var ids = await AddAsync(job, 15);

        await Together.ShouldFinishAsync(
            ("this server", Together.StartRequest(async () => { await RunAsync(job); return true; })),
            ("the other server", OtherServer.RunAsync(() => RunAsync(job))));

        _announced.ShouldBe(ids, ignoreOrder: true);
    }

    [Theory]
    [InlineData("reminders", "merchelloInvoices")]
    [InlineData("overdue", "merchelloInvoices")]
    [InlineData("discounts", "merchelloDiscounts")]
    [InlineData("upsells", "merchelloUpsellRules")]
    [InlineData("gift cards", "merchelloGiftCards")]
    [InlineData("gift card warnings", "merchelloGiftCards")]
    [InlineData("quotes", "merchelloDraftOrders")]
    public async Task AWriteThatLosesADeadlock_IsDoneAgain(string job, string table)
    {
        var ids = await AddAsync(job, 3);
        var deadlock = new DeadlockOnce(table);

        await RunAsync(job, deadlock);

        deadlock.Count.ShouldBe(1);
        _announced.ShouldBe(ids, ignoreOrder: true);
    }

    [Theory]
    [InlineData("gift cards", "merchelloGiftCards")]
    [InlineData("gift card warnings", "merchelloGiftCards")]
    [InlineData("quotes", "merchelloDraftOrders")]
    public async Task ARowThatCannotBeSaved_KeepsNoOtherFromBeingAnnounced(string job, string table)
    {
        var ids = await AddAsync(job, 3);

        await RunAsync(job, new FailsFor(ids[1], table));

        _announced.ShouldBe([ids[0], ids[2]], ignoreOrder: true);
    }

    private async Task<List<Guid>> AddAsync(string job, int count)
    {
        var data = _fixture.CreateDataBuilder();
        var db = _fixture.DbContext;
        var past = DateTime.UtcNow.AddDays(-2);
        var soon = DateTime.UtcNow.AddDays(2);
        List<Guid> ids = [];
        for (var i = 0; i < count; i++)
        {
            switch (job)
            {
                case "reminders" or "overdue":
                    var invoice = data.CreateInvoice(total: 10m);
                    invoice.DueDate = job == "overdue" ? past : soon;
                    ids.Add(invoice.Id);
                    break;
                case "discounts":
                    var discount = new Discount
                    {
                        Name = $"D{i}",
                        Status = i % 2 == 0 ? DiscountStatus.Active : DiscountStatus.Scheduled,
                        StartsAt = past,
                        EndsAt = i % 2 == 0 ? past : null
                    };
                    db.Discounts.Add(discount);
                    ids.Add(discount.Id);
                    break;
                case "upsells":
                    var rule = new UpsellRule
                    {
                        Name = $"U{i}",
                        Heading = "More",
                        Status = i % 2 == 0 ? UpsellStatus.Active : UpsellStatus.Scheduled,
                        StartsAt = past,
                        EndsAt = i % 2 == 0 ? past : null
                    };
                    db.UpsellRules.Add(rule);
                    ids.Add(rule.Id);
                    break;
                case "gift cards" or "gift card warnings":
                    var card = _fixture.GetService<GiftCardFactory>().Create(new CreateGiftCardParameters
                    {
                        InitialBalance = 10m,
                        CurrencyCode = "USD",
                        ActivateImmediately = true,
                        ExpirationDate = job == "gift cards" ? past : soon
                    });
                    db.GiftCards.Add(card);
                    ids.Add(card.Id);
                    break;
                default:
                    var quote = new DraftOrderFactory().Create($"D-{i}", "USD", "$", "USD");
                    quote.Status = DraftOrderStatus.LinkSent;
                    quote.PaymentLinkExpiresAtUtc = past;
                    db.DraftOrders.Add(quote);
                    ids.Add(quote.Id);
                    break;
            }
        }

        await data.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return ids;
    }

    private async Task RunAsync(string job, params IInterceptor[] interceptors)
    {
        using var scope = _fixture.CreateScope();
        T Create<T>() => ActivatorUtilities.CreateInstance<T>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, interceptors), new Announcements(_announced));
        switch (job)
        {
            case "reminders" or "overdue":
                await Create<InvoiceReminderService>().ProcessRemindersAsync(new InvoiceReminderSettings
                {
                    ReminderDaysBeforeDue = 7,
                    OverdueReminderIntervalDays = 7,
                    MaxOverdueReminders = 3
                });
                break;
            case "discounts":
                await Create<DiscountService>().UpdateExpiredDiscountsAsync();
                break;
            case "upsells":
                await Create<UpsellService>().UpdateExpiredUpsellsAsync();
                break;
            case "gift cards" or "gift card warnings":
                await Create<GiftCardService>().ProcessExpirationsAsync();
                break;
            default:
                await Create<DraftOrderService>().ProcessExpirationsAsync();
                break;
        }
    }

    private sealed class Announcements(ConcurrentQueue<Guid> announced) : IMerchelloNotificationPublisher
    {
        public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            announced.Enqueue(notification switch
            {
                InvoiceReminderNotification n => n.Invoice.Id,
                InvoiceOverdueNotification n => n.Invoice.Id,
                DiscountStatusChangedNotification n => n.Discount.Id,
                UpsellRuleStatusChangedNotification n => n.UpsellRule.Id,
                GiftCardExpiredNotification n => n.GiftCard.Id,
                GiftCardExpiringNotification n => n.GiftCard.Id,
                DraftOrderExpiredNotification n => n.DraftOrder.Id,
                _ => throw new InvalidOperationException($"Unexpected: {notification.GetType().Name}")
            });
            return Task.CompletedTask;
        }

        public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification => Task.FromResult(false);
    }

    /// <summary>Every update of this row fails.</summary>
    private sealed class FailsFor(Guid id, string table) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE") && command.CommandText.Contains(table) &&
                command.Parameters.Cast<DbParameter>().Any(p => string.Equals(p.Value?.ToString(), id.ToString(), StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("The row cannot be saved.");
            }
        }
    }
}
