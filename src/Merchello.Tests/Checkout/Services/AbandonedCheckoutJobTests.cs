using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Collections.Concurrent;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

/// <summary>
/// The background job reads only what it needs, in batches, and nobody gets a reminder twice or after ordering, also
/// when two servers run it.
/// </summary>
[Collection("Integration Tests")]
public class AbandonedCheckoutJobTests : IClassFixture<ServiceTestFixture>
{
    private const int BatchSize = 100;

    private readonly ServiceTestFixture _fixture;
    private readonly RowCountingInterceptor _rows = new();
    private readonly ConcurrentQueue<Guid> _published = new();
    private readonly EphemeralDataProtectionProvider _protection = new();
    private Func<Guid, Task>? _duringPublish;
    private bool _isQueued = true;

    public AbandonedCheckoutJobTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task Send_WithThousandsOfOrders_ReadsOnlyThoseOfTheBuyers()
    {
        AddEmailConfiguration();
        var waiting = AddCheckout("waiting@example.com");
        var ordered = AddCheckout("Ordered@Example.com");
        AddInvoice("ordered@example.com", isPaid: true);
        for (var i = 0; i < 3000; i++)
        {
            AddInvoice($"buyer{i}@example.com", isPaid: true);
        }

        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBe([waiting.Id]);
        (await LoadAsync(ordered.Id)).Status.ShouldBe(AbandonedCheckoutStatus.Converted);
        _rows.RowsFrom("merchelloInvoices").Sum().ShouldBe(1);
    }

    [Fact]
    public async Task Send_NothingDue_ReadsNoCheckout()
    {
        AddEmailConfiguration();
        for (var i = 0; i < 300; i++)
        {
            AddCheckout($"later{i}@example.com", sent: i % 3, hoursAgo: 0.1);
        }

        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBeEmpty();
        _rows.RowsFrom("merchelloAbandonedCheckouts").Sum().ShouldBe(0);
    }

    [Fact]
    public async Task Send_ManyDue_WorksInBatches()
    {
        AddEmailConfiguration();
        var due = Enumerable.Range(0, 250).Select(i => AddCheckout($"due{i}@example.com").Id).ToList();
        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBe(due, ignoreOrder: true);
        _rows.RowsFrom("merchelloBaskets").ShouldAllBe(rows => rows <= BatchSize);
        (await _fixture.DbContext.AbandonedCheckouts.CountAsync(ac => ac.RecoveryEmailsSent == 1)).ShouldBe(250);
    }

    [Fact]
    public async Task Send_TwoServersAtOnce_SendEachReminderOnce()
    {
        AddEmailConfiguration();
        var due = Enumerable.Range(0, 30).Select(i => AddCheckout($"due{i}@example.com").Id).ToList();
        await SaveAsync();
        _duringPublish = _ => Task.Delay(5);

        await Task.WhenAll(
            Task.Run(() => CreateService().SendScheduledRecoveryEmailsAsync()),
            Task.Run(() => CreateService().SendScheduledRecoveryEmailsAsync()));

        _published.ShouldBe(due, ignoreOrder: true);
        (await _fixture.DbContext.AbandonedCheckouts.CountAsync(ac => ac.RecoveryEmailsSent == 1)).ShouldBe(30);
    }

    /// <summary>The batch was read before the customer said no. The claim just before each reminder sees it.</summary>
    [Theory]
    [InlineData("erased")]
    [InlineData("opted out")]
    [InlineData("used the unsubscribe link")]
    public async Task Send_CustomerSaysNoWhileTheRunIsBusy_GetsNoReminder(string how)
    {
        AddEmailConfiguration();
        var customer = _fixture.CreateDataBuilder().CreateCustomer("second@example.com");
        customer.AcceptsMarketing = true;
        var first = AddCheckout("first@example.com", hoursAgo: 48);
        var second = AddCheckout("second@example.com", hoursAgo: 47);
        second.CustomerId = customer.Id;
        await SaveAsync();
        _duringPublish = async id =>
        {
            if (id != first.Id) return;
            switch (how)
            {
                case "erased":
                    (await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
                    {
                        CustomerId = customer.Id,
                        Reason = "Asked for it",
                        ConfirmationEmail = customer.Email
                    })).Success.ShouldBeTrue();
                    break;
                case "opted out":
                    (await _fixture.GetService<ICustomerService>().UpdateAsync(
                        new UpdateCustomerParameters { Id = customer.Id, AcceptsMarketing = false })).Success.ShouldBeTrue();
                    break;
                default:
                    var token = _protection.CreateProtector("Merchello.AbandonedCheckout.Unsubscribe.v1")
                        .Protect($$"""{"checkoutId":"{{second.Id}}","email":"second@example.com"}""");
                    (await CreateService().UnsubscribeAsync(token)).UpdatedCount.ShouldBe(1);
                    break;
            }
        };

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBe([first.Id]);
    }

    [Fact]
    public async Task Send_ShopperPaysWhileTheRunIsBusy_GetsNoReminder()
    {
        AddEmailConfiguration();
        var first = AddCheckout("first@example.com", hoursAgo: 48);
        var second = AddCheckout("second@example.com", hoursAgo: 47);
        await SaveAsync();
        _duringPublish = id => id == first.Id
            ? CreateService().CompleteCheckoutForBasketAsync(second.BasketId, Guid.NewGuid(), null, second.Email)
            : Task.CompletedTask;

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBe([first.Id]);
        (await LoadAsync(second.Id)).RecoveryEmailsSent.ShouldBe(0);
    }

    [Fact]
    public async Task Send_BasketPaidThroughAnOlderInvoice_GetsNoReminder()
    {
        // The invoice exists since the payment step, so before the checkout counted as abandoned
        AddEmailConfiguration();
        var checkout = AddCheckout("somebody@example.com");
        var invoice = AddInvoice("work@example.com", isPaid: true);
        invoice.BasketId = checkout.BasketId;
        invoice.DateCreated = checkout.DateAbandoned!.Value.AddHours(-1);
        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBeEmpty();
        (await LoadAsync(checkout.Id)).Status.ShouldBe(AbandonedCheckoutStatus.Converted);
    }

    [Fact]
    public async Task Send_UnpaidInvoice_DoesNotStopTheReminder()
    {
        AddEmailConfiguration();
        var checkout = AddCheckout("unpaid@example.com");
        AddInvoice("unpaid@example.com", isPaid: false).BasketId = checkout.BasketId;
        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.ShouldBe([checkout.Id]);
    }

    [Theory]
    [InlineData(false, 0, 2)]
    [InlineData(true, 1, 1)]
    public async Task Send_ThatFails_IsRepeatedOnlyWhenNothingWasQueued(bool isQueued, int countAfterFailure, int attempts)
    {
        AddEmailConfiguration();
        var checkout = AddCheckout("failing@example.com");
        await SaveAsync();
        _isQueued = isQueued;
        _duringPublish = _ => throw new InvalidOperationException("Template is broken");

        await CreateService().SendScheduledRecoveryEmailsAsync();
        var failed = await LoadAsync(checkout.Id);
        failed.RecoveryEmailsSent.ShouldBe(countAfterFailure);
        failed.LastRecoveryEmailSentUtc.HasValue.ShouldBe(isQueued);

        _isQueued = true;
        _duringPublish = null;
        await CreateService().SendScheduledRecoveryEmailsAsync();

        _published.Count.ShouldBe(attempts);
        (await LoadAsync(checkout.Id)).RecoveryEmailsSent.ShouldBe(1);
    }

    [Fact]
    public async Task Send_NothingSetUp_CountsNothing()
    {
        var checkout = AddCheckout("nobody@example.com");
        await SaveAsync();
        _isQueued = false;

        await CreateService().SendScheduledRecoveryEmailsAsync();

        (await LoadAsync(checkout.Id)).RecoveryEmailsSent.ShouldBe(0);
    }

    [Fact]
    public async Task Resend_CustomerHasOrdered_IsRefused()
    {
        AddEmailConfiguration();
        var checkout = AddCheckout("ordered@example.com");
        AddInvoice("ordered@example.com", isPaid: true);
        await SaveAsync();

        var result = await CreateService().ResendRecoveryEmailAsync(checkout.Id);

        result.Success.ShouldBeFalse();
        _published.ShouldBeEmpty();
        (await LoadAsync(checkout.Id)).Status.ShouldBe(AbandonedCheckoutStatus.Converted);
    }

    /// <summary>The link in the email would only say that the quote has ended.</summary>
    [Theory]
    [InlineData(null)] // staff deleted it
    [InlineData(DraftOrderStatus.Cancelled)]
    [InlineData(DraftOrderStatus.Expired)]
    [InlineData(DraftOrderStatus.Completed)]
    [InlineData(DraftOrderStatus.LinkSent)] // still open, but its payment link ran out
    public async Task QuoteThatEnded_GetsNoRecoveryEmail(DraftOrderStatus? status)
    {
        AddEmailConfiguration();
        var ended = AddCheckout("ended@example.com");
        AddQuote(ended, status, linkExpiresInHours: status == DraftOrderStatus.LinkSent ? -1 : 24);
        var endedBeforeItWasAbandoned = AddCheckout("ended-early@example.com", AbandonedCheckoutStatus.Active);
        AddQuote(endedBeforeItWasAbandoned, status, linkExpiresInHours: status == DraftOrderStatus.LinkSent ? -1 : 24);
        var open = AddCheckout("open@example.com");
        AddQuote(open, DraftOrderStatus.LinkSent, linkExpiresInHours: 24);
        var ordinary = AddCheckout("ordinary@example.com");
        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();
        await CreateService().DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));
        var resent = await CreateService().ResendRecoveryEmailAsync(ended.Id);

        _published.ShouldBe([open.Id, ordinary.Id], ignoreOrder: true);
        resent.Success.ShouldBeFalse();
        (await LoadAsync(ended.Id)).RecoveryEmailsSent.ShouldBe(0);
    }

    /// <summary>Checkouts of agents that were tracked by an earlier version.</summary>
    [Fact]
    public async Task CheckoutOfAnAgent_GetsNoRecoveryEmail()
    {
        AddEmailConfiguration();
        var agent = AddCheckout("agent@example.com");
        var agentBeforeItWasAbandoned = AddCheckout("agent-early@example.com", AbandonedCheckoutStatus.Active);
        foreach (var checkout in new[] { agent, agentBeforeItWasAbandoned })
        {
            AgentBasket.SetAgentBasket(_fixture.DbContext.Baskets.Local.Single(b => b.Id == checkout.BasketId));
        }

        var ordinary = AddCheckout("ordinary@example.com");
        await SaveAsync();

        await CreateService().SendScheduledRecoveryEmailsAsync();
        await CreateService().DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));
        var resent = await CreateService().ResendRecoveryEmailAsync(agent.Id);

        _published.ShouldBe([ordinary.Id]);
        resent.Success.ShouldBeFalse();
        (await LoadAsync(agent.Id)).RecoveryEmailsSent.ShouldBe(0);
    }

    [Fact]
    public async Task Resend_ClickedTwice_SendsOnce()
    {
        AddEmailConfiguration();
        var checkout = AddCheckout("twice@example.com");
        await SaveAsync();
        // The second click arrives while the first is still sending
        _duringPublish = async id =>
        {
            _duringPublish = null;
            (await CreateService().ResendRecoveryEmailAsync(id)).Success.ShouldBeFalse();
        };

        (await CreateService().ResendRecoveryEmailAsync(checkout.Id)).Success.ShouldBeTrue();

        _published.ShouldBe([checkout.Id]);
        (await LoadAsync(checkout.Id)).RecoveryEmailsSent.ShouldBe(1);
    }

    [Fact]
    public async Task Detect_ManyStale_WorksInBatches()
    {
        for (var i = 0; i < 250; i++)
        {
            AddCheckout($"stale{i}@example.com", AbandonedCheckoutStatus.Active);
        }

        AddCheckout(null, AbandonedCheckoutStatus.Active);
        await SaveAsync();

        await CreateService().DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        _published.Distinct().Count().ShouldBe(250);
        _published.Count.ShouldBe(250);
        _rows.RowsFrom("merchelloBaskets").ShouldAllBe(rows => rows <= BatchSize);
        (await _fixture.DbContext.AbandonedCheckouts.CountAsync()).ShouldBe(250);
        (await _fixture.DbContext.AbandonedCheckouts.CountAsync(ac =>
            ac.Status == AbandonedCheckoutStatus.Abandoned && ac.RecoveryToken != null)).ShouldBe(250);
    }

    [Fact]
    public async Task Detect_TwoServersAtOnce_AnnounceEachCheckoutOnce()
    {
        var stale = Enumerable.Range(0, 150).Select(i => AddCheckout($"stale{i}@example.com", AbandonedCheckoutStatus.Active).Id).ToList();
        await SaveAsync();

        await Task.WhenAll(
            Task.Run(() => CreateService().DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1))),
            Task.Run(() => CreateService().DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1))));

        _published.ShouldBe(stale, ignoreOrder: true);
    }

    [Fact]
    public async Task Detect_LosesADeadlock_StillAnnouncesEachCheckoutOnce()
    {
        var stale = Enumerable.Range(0, 3).Select(i => AddCheckout($"stale{i}@example.com", AbandonedCheckoutStatus.Active).Id).ToList();
        await SaveAsync();
        var deadlock = new DeadlockOnce("merchelloAbandonedCheckouts", occurrence: 2);

        await CreateService(deadlock).DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        deadlock.Count.ShouldBe(1);
        _published.ShouldBe(stale, ignoreOrder: true);
    }

    /// <summary>The claim of a reminder loses it. Without another try nobody would send that one until the next run.</summary>
    [Fact]
    public async Task Send_LosesADeadlock_StillSendsEachReminderOnce()
    {
        AddEmailConfiguration();
        var due = Enumerable.Range(0, 3).Select(i => AddCheckout($"due{i}@example.com").Id).ToList();
        await SaveAsync();
        var deadlock = new DeadlockOnce("merchelloAbandonedCheckouts");

        await CreateService(deadlock).SendScheduledRecoveryEmailsAsync();

        deadlock.Count.ShouldBe(1);
        _published.ShouldBe(due, ignoreOrder: true);
    }

    [Fact]
    public async Task Expire_ReadsNoCheckout()
    {
        for (var i = 0; i < 20; i++)
        {
            AddCheckout($"old{i}@example.com", hoursAgo: 24 * 40);
        }

        var recent = AddCheckout("recent@example.com");
        await SaveAsync();

        await CreateService().ExpireOldRecoveriesAsync(TimeSpan.FromDays(30));

        _rows.RowsFrom("merchelloAbandonedCheckouts").Sum().ShouldBe(0);
        (await _fixture.DbContext.AbandonedCheckouts.CountAsync(ac =>
            ac.Status == AbandonedCheckoutStatus.Expired && ac.DateExpired != null)).ShouldBe(20);
        (await LoadAsync(recent.Id)).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
    }

    private AbandonedCheckoutService CreateService(params IInterceptor[] interceptors) => new(
        InterceptedScopeProviderFactory.Create(_fixture, [_rows, .. interceptors]),
        CreatePublisher(),
        Options.Create(new AbandonedCheckoutSettings()),
        _fixture.GetService<IOptions<MerchelloSettings>>(),
        NullLogger<AbandonedCheckoutService>.Instance,
        currencyService: _fixture.GetService<ICurrencyService>(),
        dataProtectionProvider: _protection);

    private IMerchelloNotificationPublisher CreatePublisher()
    {
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(x => x.PublishAsync(It.IsAny<CheckoutAbandonedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedNotification, CancellationToken>((n, _) => _published.Enqueue(n.AbandonedCheckoutId))
            .Returns(Task.CompletedTask);
        publisher.Setup(x => x.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (CheckoutAbandonedFirstNotification n, CancellationToken _) =>
            {
                _published.Enqueue(n.AbandonedCheckoutId);
                if (_isQueued)
                {
                    n.State["EmailsQueued"] = 1;
                }

                if (_duringPublish is { } duringPublish)
                {
                    await duringPublish(n.AbandonedCheckoutId);
                }
            });
        return publisher.Object;
    }

    private AbandonedCheckout AddCheckout(
        string? email,
        AbandonedCheckoutStatus status = AbandonedCheckoutStatus.Abandoned,
        int sent = 0,
        double hoursAgo = 48)
    {
        var basket = new BasketFactory().Create(null, "USD", "$");
        basket.LineItems.Add(LineItemFactory.CreateCustomLineItem(
            Guid.Empty, "Item", "ITEM-1", 10m, cost: 0m, quantity: 1, isTaxable: false, taxRate: 0m));
        _fixture.DbContext.Baskets.Add(basket);
        var at = DateTime.UtcNow.AddHours(-hoursAgo);
        var checkout = new AbandonedCheckout
        {
            BasketId = basket.Id,
            Email = email,
            Status = status,
            DateCreated = at,
            LastActivityUtc = at,
            DateAbandoned = status == AbandonedCheckoutStatus.Active ? null : at,
            RecoveryEmailsSent = sent,
            LastRecoveryEmailSentUtc = sent > 0 ? at : null,
            ItemCount = 1
        };
        _fixture.DbContext.AbandonedCheckouts.Add(checkout);
        return checkout;
    }

    private void AddQuote(AbandonedCheckout checkout, DraftOrderStatus? status, int linkExpiresInHours)
    {
        var draft = new DraftOrderFactory().Create($"D-{Guid.NewGuid():N}"[..12], "USD", "$", "USD");
        draft.PaymentLinkExpiresAtUtc = DateTime.UtcNow.AddHours(linkExpiresInHours);
        if (status is { } value)
        {
            draft.Status = value;
            _fixture.DbContext.DraftOrders.Add(draft);
        }

        var basket = _fixture.DbContext.Baskets.Local.Single(b => b.Id == checkout.BasketId);
        basket.SetProtectedExtendedData(new Dictionary<string, string> { [Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString() });
    }

    private Invoice AddInvoice(string email, bool isPaid)
    {
        var invoice = _fixture.CreateDataBuilder().CreateInvoice(customerEmail: email, total: 100m);
        invoice.DateCreated = DateTime.UtcNow.AddMinutes(-30);
        if (isPaid)
        {
            _fixture.DbContext.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                Amount = 100m,
                CurrencyCode = "USD",
                PaymentType = PaymentType.Payment,
                PaymentSuccess = true,
                DateCreated = DateTime.UtcNow.AddMinutes(-30)
            });
        }

        return invoice;
    }

    private void AddEmailConfiguration() =>
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "First reminder",
            Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
            Enabled = true,
            TemplatePath = "AbandonedCartFirst.cshtml",
            ToExpression = "{{email}}",
            SubjectExpression = "You left items behind"
        });

    private async Task SaveAsync()
    {
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<AbandonedCheckout> LoadAsync(Guid id) =>
        _fixture.DbContext.AbandonedCheckouts.AsNoTracking().SingleAsync(ac => ac.Id == id);
}
