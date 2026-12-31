using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.BuiltIn;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reviews;

/// <summary>
/// SQLite integration tests for <see cref="ReviewInvitationJob"/> covering initial dispatch,
/// single reminder dispatch, opt-out/cancelled/disabled guards, max-attempt failure transitions,
/// and transient SQLite lock recovery without duplicate sends or token invalidation (S01-01, S14-01).
/// </summary>
[Collection("Integration Tests")]
public class ReviewInvitationJobTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReviewInvitationJobTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task InitialDispatch_PersistsMatchingTokenHashAndMarksSent()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "buyer@example.com", total: 99m);
        invoice.InvoiceNumber = "INV-REV-1001";
        await builder.SaveChangesAsync();

        var invitation = new ReviewInvitation
        {
            InvoiceId = invoice.Id,
            CustomerEmail = "buyer@example.com",
            CustomerName = "Buyer One",
            Status = ReviewInvitationStatus.Scheduled,
            ScheduledForUtc = DateTime.UtcNow.AddMinutes(-10),
            TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
        };
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();

        var captured = new List<ReviewInvitationDispatchRequest>();
        var providerMock = CreateProviderMock(req =>
        {
            captured.Add(req);
            return Task.FromResult(ReviewInvitationDispatchResult.Ok("ext-ref-1001"));
        });

        using var sp = BuildScopedProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerMock.Object);

        var job = CreateJob(sp.GetRequiredService<IServiceScopeFactory>());
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);

        captured.Count.ShouldBe(1);
        captured[0].IsReminder.ShouldBeFalse();
        captured[0].InvoiceNumber.ShouldBe("INV-REV-1001");
        var rawToken = ExtractRawToken(captured[0].SubmitUrl);
        rawToken.ShouldNotBeNullOrWhiteSpace();

        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
        persisted.Status.ShouldBe(ReviewInvitationStatus.Sent);
        persisted.SentAtUtc.ShouldNotBeNull();
        persisted.ExternalReferenceId.ShouldBe("ext-ref-1001");
        persisted.AttemptCount.ShouldBe(1);
        persisted.LastError.ShouldBeNull();
        persisted.TokenHash.ShouldBe(ReviewFactory.ComputeTokenHash(rawToken));
    }

    [Fact]
    public async Task ReminderDispatch_SendsSingleFollowUpAndDoesNotRepeat()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "reminder@example.com", total: 55m);
        await builder.SaveChangesAsync();

        var invitation = new ReviewInvitation
        {
            InvoiceId = invoice.Id,
            CustomerEmail = "reminder@example.com",
            CustomerName = "Reminder Buyer",
            Status = ReviewInvitationStatus.Sent,
            ScheduledForUtc = DateTime.UtcNow.AddDays(-12),
            SentAtUtc = DateTime.UtcNow.AddDays(-10),
            TokenHash = ReviewFactory.ComputeTokenHash(ReviewFactory.GenerateRawToken()),
            TokenExpiresUtc = DateTime.UtcNow.AddDays(30),
            AttemptCount = 1
        };
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();

        var captured = new List<ReviewInvitationDispatchRequest>();
        var providerMock = CreateProviderMock(req =>
        {
            captured.Add(req);
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        });

        using var sp = BuildScopedProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerMock.Object,
            configureReviews: r =>
            {
                r.SendReminderEmail = true;
                r.ReminderDelayDays = 5;
            });

        var job = CreateJob(sp.GetRequiredService<IServiceScopeFactory>());
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);

        captured.Count.ShouldBe(1);
        captured[0].IsReminder.ShouldBeTrue();
        var reminderRawToken = ExtractRawToken(captured[0].SubmitUrl);

        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
        persisted.Status.ShouldBe(ReviewInvitationStatus.Sent);
        persisted.ReminderSentAtUtc.ShouldNotBeNull();
        persisted.ReminderTokenHash.ShouldBe(ReviewFactory.ComputeTokenHash(reminderRawToken));
        persisted.TokenHash.ShouldBe(invitation.TokenHash);
    }

    [Fact]
    public async Task OptedOutCancelledDisabledOrUnsupportedProvider_DoesNotDispatch()
    {
        var builder = _fixture.CreateDataBuilder();
        var inv1 = builder.CreateInvoice(customerEmail: "optout@example.com", total: 20m);
        var inv2 = builder.CreateInvoice(customerEmail: "cancel@example.com", total: 20m);
        var inv3 = builder.CreateInvoice(customerEmail: "scheduled@example.com", total: 20m);
        await builder.SaveChangesAsync();

        _fixture.DbContext.ReviewInvitations.AddRange(
            new ReviewInvitation
            {
                InvoiceId = inv1.Id,
                CustomerEmail = "optout@example.com",
                TokenHash = ReviewFactory.ComputeTokenHash(ReviewFactory.GenerateRawToken()),
                Status = ReviewInvitationStatus.OptedOut,
                ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5),
                TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
            },
            new ReviewInvitation
            {
                InvoiceId = inv2.Id,
                CustomerEmail = "cancel@example.com",
                TokenHash = ReviewFactory.ComputeTokenHash(ReviewFactory.GenerateRawToken()),
                Status = ReviewInvitationStatus.Cancelled,
                ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5),
                TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
            },
            new ReviewInvitation
            {
                InvoiceId = inv3.Id,
                CustomerEmail = "scheduled@example.com",
                TokenHash = ReviewFactory.ComputeTokenHash(ReviewFactory.GenerateRawToken()),
                Status = ReviewInvitationStatus.Scheduled,
                ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5),
                TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
            });
        await _fixture.DbContext.SaveChangesAsync();

        var callCount = 0;
        var unsupportedProvider = CreateProviderMock(
            _ =>
            {
                callCount++;
                return Task.FromResult(ReviewInvitationDispatchResult.Ok());
            },
            supportsInvitations: false);

        using (var spUnsupported = BuildScopedProvider(
                   _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                   unsupportedProvider.Object))
        {
            var job = CreateJob(spUnsupported.GetRequiredService<IServiceScopeFactory>());
            await job.ProcessStoreInvitationsAsync(spUnsupported, store: null, CancellationToken.None);
        }

        callCount.ShouldBe(0);

        var supportedProvider = CreateProviderMock(_ =>
        {
            callCount++;
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        });

        using (var spDisabled = BuildScopedProvider(
                   _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                   supportedProvider.Object,
                   configureReviews: r => r.EnableReviewInvitations = false))
        {
            var job = CreateJob(spDisabled.GetRequiredService<IServiceScopeFactory>());
            await job.ProcessStoreInvitationsAsync(spDisabled, store: null, CancellationToken.None);
        }

        callCount.ShouldBe(0);

        // Now enable invitations — only the Scheduled invitation should dispatch (OptedOut and Cancelled remain skipped)
        var dispatchedEmails = new List<string>();
        var trackingProvider = CreateProviderMock(req =>
        {
            dispatchedEmails.Add(req.Invitation.CustomerEmail);
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        });

        using (var spEnabled = BuildScopedProvider(
                   _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                   trackingProvider.Object))
        {
            var job = CreateJob(spEnabled.GetRequiredService<IServiceScopeFactory>());
            await job.ProcessStoreInvitationsAsync(spEnabled, store: null, CancellationToken.None);
        }

        dispatchedEmails.ShouldBe(["scheduled@example.com"]);
    }

    [Fact]
    public async Task FailedDispatch_TransitionsToFailedAfterMaxAttempts()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "fail@example.com", total: 40m);
        await builder.SaveChangesAsync();

        var invitation = new ReviewInvitation
        {
            InvoiceId = invoice.Id,
            CustomerEmail = "fail@example.com",
            Status = ReviewInvitationStatus.Scheduled,
            ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5),
            TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
        };
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();

        var providerMock = CreateProviderMock(_ =>
            Task.FromResult(ReviewInvitationDispatchResult.Failed("SMTP 550 temporary failure")));

        using var sp = BuildScopedProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerMock.Object);
        var job = CreateJob(sp.GetRequiredService<IServiceScopeFactory>());

        // Attempts 1 & 2 remain Scheduled with LastError recorded
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);

        await using (var midDb = _fixture.CreateDbContext())
        {
            var mid = await midDb.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
            mid.Status.ShouldBe(ReviewInvitationStatus.Scheduled);
            mid.AttemptCount.ShouldBe(2);
            mid.LastError.ShouldBe("SMTP 550 temporary failure");
        }

        // Attempt 3 hits MaxAttempts and transitions to Failed
        await job.ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);

        await using var finalDb = _fixture.CreateDbContext();
        var finalRow = await finalDb.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
        finalRow.Status.ShouldBe(ReviewInvitationStatus.Failed);
        finalRow.AttemptCount.ShouldBe(3);
    }

    [Fact]
    public async Task S01_01_TransientSqliteBusyOnWriteScope_DoesNotReplaySendOrInvalidateToken()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "busy@example.com", total: 75m);
        await builder.SaveChangesAsync();

        var invitation = new ReviewInvitation
        {
            InvoiceId = invoice.Id,
            CustomerEmail = "busy@example.com",
            Status = ReviewInvitationStatus.Scheduled,
            ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5),
            TokenExpiresUtc = DateTime.UtcNow.AddDays(30)
        };
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();

        // Inject a genuine SQLITE_BUSY (code 5) on the FIRST writeScope save that transitions Status -> Sent
        var faultInterceptor = new OneShotSqliteBusyInterceptor(ctx =>
            ctx.ChangeTracker.Entries<ReviewInvitation>()
                .Any(e => e.Entity.Id == invitation.Id && e.Entity.Status == ReviewInvitationStatus.Sent));
        var interceptedScopeProvider = InterceptedScopeProviderFactory.Create(_fixture, faultInterceptor);

        var dispatchedTokens = new List<string>();
        var providerMock = CreateProviderMock(req =>
        {
            dispatchedTokens.Add(ExtractRawToken(req.SubmitUrl));
            return Task.FromResult(ReviewInvitationDispatchResult.Ok("ext-busy-1"));
        });

        using var sp = BuildScopedProvider(interceptedScopeProvider, providerMock.Object);
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        var job = CreateJob(scopeFactory);

        // Execute through MultiStoreBackgroundJobHelper just like the live BackgroundService loop
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            scopeFactory,
            NullLogger.Instance,
            nameof(ReviewInvitationJob),
            job.ProcessStoreInvitationsAsync,
            CancellationToken.None);

        faultInterceptor.FaultsInjected.ShouldBe(1);
        dispatchedTokens.Count.ShouldBe(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
        persisted.Status.ShouldBe(ReviewInvitationStatus.Sent);
        persisted.AttemptCount.ShouldBe(1);
        persisted.ExternalReferenceId.ShouldBe("ext-busy-1");
        persisted.TokenHash.ShouldBe(ReviewFactory.ComputeTokenHash(dispatchedTokens[0]));
    }

    [Fact]
    public async Task Reminder_LeavesTheLinkOfTheFirstEmailValid()
    {
        var firstToken = ReviewFactory.GenerateRawToken();
        var invitation = await SeedSentInvitationAsync(firstToken, tokenExpiresUtc: DateTime.UtcNow.AddDays(3));
        var captured = new List<ReviewInvitationDispatchRequest>();

        await RunAsync(req =>
        {
            captured.Add(req);
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        });

        var reminderToken = ExtractRawToken(captured.ShouldHaveSingleItem().SubmitUrl);
        reminderToken.ShouldNotBe(firstToken);
        var reviews = _fixture.GetService<IReviewService>();
        foreach (var token in new[] { firstToken, reminderToken })
        {
            var page = (await reviews.GetInvitationByTokenAsync(token)).ShouldNotBeNull();
            page.InvitationId.ShouldBe(invitation.Id);
            page.IsExpired.ShouldBeFalse();
        }

        (await ReadAsync(invitation.Id)).TokenExpiresUtc.ShouldBeGreaterThan(DateTime.UtcNow.AddDays(59));

        // The unsubscribe link of either e-mail stops both
        (await reviews.OptOutInvitationAsync(firstToken)).ShouldBeTrue();
        (await reviews.GetInvitationByTokenAsync(reminderToken)).ShouldNotBeNull().IsOptedOut.ShouldBeTrue();
    }

    /// <summary>
    /// The link of the first e-mail lives 60 days, and the delay can be 90.
    /// </summary>
    [Theory]
    [InlineData(60, 61, true)]
    [InlineData(90, 91, true)]
    [InlineData(90, 89, false)] // Not due yet
    [InlineData(90, 98, false)] // Too old, for example when reminders are switched on later
    [InlineData(5, 61, false)]
    public async Task Reminder_WithALongDelay_IsSentAfterTheFirstLinkExpired(int delayDays, int sentDaysAgo, bool isSent)
    {
        var firstToken = ReviewFactory.GenerateRawToken();
        var invitation = await SeedSentInvitationAsync(firstToken, tokenExpiresUtc: DateTime.UtcNow.AddDays(60 - sentDaysAgo));
        await using (var db = _fixture.CreateDbContext())
        {
            await db.ReviewInvitations.Where(i => i.Id == invitation.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.SentAtUtc, DateTime.UtcNow.AddDays(-sentDaysAgo)));
        }

        var links = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            await RunAsync(
                request =>
                {
                    links.Add(request.SubmitUrl!);
                    return Task.FromResult(ReviewInvitationDispatchResult.Ok());
                },
                configureReviews: r => r.ReminderDelayDays = delayDays);
        }

        links.Count.ShouldBe(isSent ? 1 : 0);
        if (isSent)
        {
            var reviews = _fixture.GetService<IReviewService>();
            (await reviews.GetInvitationByTokenAsync(ExtractRawToken(links[0]))).ShouldNotBeNull().IsExpired.ShouldBeFalse();
            (await reviews.GetInvitationByTokenAsync(firstToken)).ShouldNotBeNull().IsExpired.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task FailedReminder_KeepsTheFirstLink_WaitsAndGivesUp()
    {
        var firstToken = ReviewFactory.GenerateRawToken();
        var expiresUtc = DateTime.UtcNow.AddDays(20);
        var invitation = await SeedSentInvitationAsync(firstToken, expiresUtc);
        var sends = 0;
        Task<ReviewInvitationDispatchResult> Fail(ReviewInvitationDispatchRequest _)
        {
            sends++;
            return Task.FromResult(ReviewInvitationDispatchResult.Failed("SMTP 451"));
        }

        await RunAsync(Fail);
        await RunAsync(Fail);
        sends.ShouldBe(1, "the next try waits, it does not run in the next cycle");

        for (var i = 0; i < 10; i++)
        {
            await MakeDueAsync(invitation.Id);
            await RunAsync(Fail);
        }

        sends.ShouldBe(5);
        var row = await ReadAsync(invitation.Id);
        row.ReminderSentAtUtc.ShouldBeNull();
        row.LastError.ShouldBe("SMTP 451");
        row.Status.ShouldBe(ReviewInvitationStatus.Sent);
        row.TokenHash.ShouldBe(ReviewFactory.ComputeTokenHash(firstToken));
        row.TokenExpiresUtc.ShouldBe(expiresUtc, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmailQueuedBeforeTheSiteStopped_IsNotSentAgain(bool isReminder)
    {
        var token = ReviewFactory.GenerateRawToken();
        var invitation = isReminder
            ? await SeedSentInvitationAsync(ReviewFactory.GenerateRawToken())
            : await SeedScheduledInvitationAsync();
        await ChangeAsync(invitation.Id, i =>
        {
            i.AttemptCount++;
            if (isReminder)
            {
                i.ReminderTokenHash = ReviewFactory.ComputeTokenHash(token);
            }
            else
            {
                i.TokenHash = ReviewFactory.ComputeTokenHash(token);
            }
        });
        _fixture.DbContext.OutboundDeliveries.Add(new OutboundDelivery
        {
            DeliveryType = OutboundDeliveryType.Email,
            EntityType = "ReviewInvitation",
            EntityId = invitation.Id,
            Topic = isReminder ? Constants.EmailTopics.ReviewReminder : Constants.EmailTopics.ReviewRequest
        });
        await _fixture.DbContext.SaveChangesAsync();
        var sends = 0;

        await RunAsync(_ =>
        {
            sends++;
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        });

        sends.ShouldBe(0);
        var row = await ReadAsync(invitation.Id);
        row.Status.ShouldBe(ReviewInvitationStatus.Sent);
        (isReminder ? row.ReminderSentAtUtc : row.SentAtUtc).ShouldNotBeNull();
        (await _fixture.GetService<IReviewService>().GetInvitationByTokenAsync(token)).ShouldNotBeNull();
    }

    [Fact]
    public async Task SiteStoppedDuringTheLastTry_EndsAsFailed()
    {
        var invitation = await SeedScheduledInvitationAsync();
        await ChangeAsync(invitation.Id, i => i.AttemptCount = 3);

        await RunAsync(_ => throw new InvalidOperationException("must not send"));

        var row = await ReadAsync(invitation.Id);
        row.Status.ShouldBe(ReviewInvitationStatus.Failed);
        row.LastError.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondServer_WhileTheFirstIsSending_DoesNotSendAgain(bool isReminder)
    {
        var invitation = isReminder
            ? await SeedSentInvitationAsync(ReviewFactory.GenerateRawToken())
            : await SeedScheduledInvitationAsync();
        var sends = 0;

        await RunAsync(async _ =>
        {
            sends++;
            await RunAsync(_ =>
            {
                sends++;
                return Task.FromResult(ReviewInvitationDispatchResult.Ok());
            });
            return ReviewInvitationDispatchResult.Ok();
        });

        sends.ShouldBe(1);
        (await ReadAsync(invitation.Id)).Status.ShouldBe(ReviewInvitationStatus.Sent);
    }

    /// <summary>
    /// Guards the claim, which was rewritten: it now looks at <c>ScheduledForUtc</c> too, and a reminder no longer changes the
    /// first token. The earlier claim passed this as well.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoServers_ThatReadTheSameInvitation_SendItOnce(bool isReminder)
    {
        var invitation = isReminder
            ? await SeedSentInvitationAsync(ReviewFactory.GenerateRawToken())
            : await SeedScheduledInvitationAsync();
        var sends = 0;

        // Both servers have read the due invitation when they ask for its payment status
        using var bothHaveRead = new Barrier(2);
        var payments = new Mock<IPaymentService>();
        payments
            .Setup(p => p.GetInvoicePaymentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                bothHaveRead.SignalAndWait(TimeSpan.FromSeconds(20)).ShouldBeTrue();
                return Task.FromResult(InvoicePaymentStatus.Paid);
            });

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => RunAsync(
            _ =>
            {
                Interlocked.Increment(ref sends);
                return Task.FromResult(ReviewInvitationDispatchResult.Ok());
            },
            payments.Object))));

        sends.ShouldBe(1);
        (await ReadAsync(invitation.Id)).AttemptCount.ShouldBe(isReminder ? 2 : 1);
    }

    [Fact]
    public async Task CustomerOptsOutWhileTheEmailIsSent_StaysOptedOut()
    {
        var invitation = await SeedScheduledInvitationAsync();

        await RunAsync(async req =>
        {
            await _fixture.GetService<IReviewService>().OptOutInvitationAsync(ExtractRawToken(req.SubmitUrl));
            return ReviewInvitationDispatchResult.Ok();
        });

        (await ReadAsync(invitation.Id)).Status.ShouldBe(ReviewInvitationStatus.OptedOut);
    }

    [Fact]
    public async Task ReminderWithoutAnEnabledEmail_IsNotSent_AndIsTriedOnce()
    {
        var firstToken = ReviewFactory.GenerateRawToken();
        var invitation = await SeedSentInvitationAsync(firstToken);
        var published = 0;
        var provider = CreateMerchelloProvider(hasEnabledEmail: false, _ => published++);

        for (var i = 0; i < 5; i++)
        {
            await RunAsync(provider);
            await MakeDueAsync(invitation.Id);
        }

        published.ShouldBe(1);
        var row = await ReadAsync(invitation.Id);
        row.ReminderSentAtUtc.ShouldBeNull();
        row.Status.ShouldBe(ReviewInvitationStatus.Sent);
        row.LastError.ShouldBe("There is no enabled e-mail for review reminders.");
        (await _fixture.GetService<IReviewService>().GetInvitationByTokenAsync(firstToken)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmailThatCouldNotBeQueued_IsTriedAgain(bool isReminder)
    {
        var invitation = isReminder
            ? await SeedSentInvitationAsync(ReviewFactory.GenerateRawToken())
            : await SeedScheduledInvitationAsync();
        var published = 0;
        var provider = CreateMerchelloProvider(hasEnabledEmail: true, notification =>
        {
            if (++published == 2)
            {
                notification.State["EmailsQueued"] = 1;
            }
        });

        await RunAsync(provider);
        var failed = await ReadAsync(invitation.Id);
        (isReminder ? failed.ReminderSentAtUtc : failed.SentAtUtc).ShouldBeNull();
        failed.LastError.ShouldNotBeNullOrWhiteSpace();

        await MakeDueAsync(invitation.Id);
        await RunAsync(provider);

        published.ShouldBe(2);
        var row = await ReadAsync(invitation.Id);
        row.Status.ShouldBe(ReviewInvitationStatus.Sent);
        (isReminder ? row.ReminderSentAtUtc : row.SentAtUtc).ShouldNotBeNull();
        row.LastError.ShouldBeNull();
    }

    [Theory]
    [InlineData("InvoiceCancelled", false)]
    [InlineData("InvoiceCancelled", true)]
    [InlineData("InvoiceDeleted", false)]
    [InlineData("OrdersCancelled", false)]
    [InlineData("OrdersCancelled", true)]
    [InlineData("Refunded", false)]
    [InlineData("Refunded", true)]
    [InlineData("Returned", false)]
    [InlineData("Returned", true)]
    [InlineData("CustomerErased", false)]
    [InlineData("CustomerErased", true)]
    [InlineData("ConsentWithdrawn", false)]
    [InlineData("ConsentWithdrawn", true)]
    public async Task OrderThatEndedSinceTheInvitationWasPlanned_GetsNoEmail(string change, bool isReminder)
    {
        var firstToken = ReviewFactory.GenerateRawToken();
        var (invitation, order, line) = await SeedOrderAsync(isReminder ? firstToken : null);
        await ApplyChangeAsync(change, invitation, order, line);
        var sends = 0;

        for (var i = 0; i < 2; i++)
        {
            await RunAsync(
                _ =>
                {
                    sends++;
                    return Task.FromResult(ReviewInvitationDispatchResult.Ok());
                },
                _fixture.GetService<IPaymentService>(),
                r => r.RequireMarketingConsent = change == "ConsentWithdrawn");
            await MakeDueAsync(invitation.Id);
        }

        sends.ShouldBe(0);
        var row = await ReadAsync(invitation.Id);
        row.LastError.ShouldNotBeNullOrWhiteSpace();
        row.ReminderSentAtUtc.ShouldBeNull();
        if (isReminder)
        {
            // The first e-mail was right when it went out, so its link still works
            row.Status.ShouldBe(ReviewInvitationStatus.Sent);
            (await _fixture.GetService<IReviewService>().GetInvitationByTokenAsync(firstToken))
                .ShouldNotBeNull().IsOptedOut.ShouldBeFalse();
        }
        else
        {
            row.Status.ShouldBe(ReviewInvitationStatus.Cancelled);
        }
    }

    /// <summary>
    /// Guards the check of the order just before sending: it must not stop the e-mails of orders that the customer kept.
    /// Without that check these were sent too.
    /// </summary>
    [Theory]
    [InlineData("None")]
    [InlineData("PartlyRefunded")]
    [InlineData("PartlyReturned")]
    [InlineData("ReturnRejected")]
    [InlineData("Exchanged")]
    public async Task OrderTheCustomerKept_GetsTheEmail(string change)
    {
        var (invitation, order, line) = await SeedOrderAsync(firstToken: null);
        await ApplyChangeAsync(change, invitation, order, line);
        var sends = 0;

        await RunAsync(
            _ =>
            {
                sends++;
                return Task.FromResult(ReviewInvitationDispatchResult.Ok());
            },
            _fixture.GetService<IPaymentService>());

        sends.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderOnHold_WaitsADayAndIsThenSent(bool isReminder)
    {
        var (invitation, order, _) = await SeedOrderAsync(isReminder ? ReviewFactory.GenerateRawToken() : null);
        await SetOrderStatusAsync(order.Id, OrderStatus.OnHold);
        var sends = 0;
        Task<ReviewInvitationDispatchResult> Send(ReviewInvitationDispatchRequest _)
        {
            sends++;
            return Task.FromResult(ReviewInvitationDispatchResult.Ok());
        }

        var payments = _fixture.GetService<IPaymentService>();
        await RunAsync(Send, payments);

        var waiting = await ReadAsync(invitation.Id);
        waiting.AttemptCount.ShouldBe(invitation.AttemptCount);
        waiting.ScheduledForUtc.ShouldBeGreaterThan(DateTime.UtcNow.AddHours(23));
        sends.ShouldBe(0);

        await SetOrderStatusAsync(order.Id, OrderStatus.Shipped);
        await MakeDueAsync(invitation.Id);
        await RunAsync(Send, payments);
        sends.ShouldBe(1);
    }

    private async Task<ReviewInvitation> SeedScheduledInvitationAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "buyer@example.com", total: 40m);
        await builder.SaveChangesAsync();
        return await SeedInvitationAsync(invoice, firstToken: null, DateTime.UtcNow.AddDays(30));
    }

    private async Task<ReviewInvitation> SeedSentInvitationAsync(string firstToken, DateTime? tokenExpiresUtc = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(customerEmail: "buyer@example.com", total: 40m);
        await builder.SaveChangesAsync();
        return await SeedInvitationAsync(invoice, firstToken, tokenExpiresUtc ?? DateTime.UtcNow.AddDays(30));
    }

    private async Task<(ReviewInvitation Invitation, Order Order, LineItem Line)> SeedOrderAsync(string? firstToken)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Mug", builder.CreateTaxGroup("Standard", 20m));
        var product = builder.CreateProduct("Mug", root, 20m);
        var customer = builder.CreateCustomer("buyer@example.com", "Alex", "Buyer");
        customer.AcceptsMarketing = true;
        var invoice = builder.CreateInvoice("buyer@example.com", 40m, customer);
        builder.CreatePayment(invoice, 40m, invoice.CurrencyCode);
        var warehouse = builder.CreateWarehouse("Main");
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse, 0m));
        var line = builder.CreateLineItem(order, product, name: "Mug", quantity: 2, amount: 20m);
        await builder.SaveChangesAsync();
        return (await SeedInvitationAsync(invoice, firstToken, DateTime.UtcNow.AddDays(30)), order, line);
    }

    private async Task<ReviewInvitation> SeedInvitationAsync(Invoice invoice, string? firstToken, DateTime tokenExpiresUtc)
    {
        var invitation = new ReviewInvitation
        {
            InvoiceId = invoice.Id,
            CustomerId = invoice.CustomerId == Guid.Empty ? null : invoice.CustomerId,
            CustomerEmail = "buyer@example.com",
            CustomerName = "Alex Buyer",
            Status = firstToken == null ? ReviewInvitationStatus.Scheduled : ReviewInvitationStatus.Sent,
            ScheduledForUtc = DateTime.UtcNow.AddDays(-12),
            SentAtUtc = firstToken == null ? null : DateTime.UtcNow.AddDays(-10),
            AttemptCount = firstToken == null ? 0 : 1,
            TokenHash = ReviewFactory.ComputeTokenHash(firstToken ?? ReviewFactory.GenerateRawToken()),
            TokenExpiresUtc = tokenExpiresUtc
        };
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invitation;
    }

    private async Task ApplyChangeAsync(string change, ReviewInvitation invitation, Order order, LineItem line)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invitation.InvoiceId);
        var customer = await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId);
        switch (change)
        {
            case "InvoiceCancelled":
                invoice.IsCancelled = true;
                break;
            case "InvoiceDeleted":
                invoice.IsDeleted = true;
                break;
            case "OrdersCancelled":
                (await db.Orders.SingleAsync(o => o.Id == order.Id)).Status = OrderStatus.Cancelled;
                break;
            case "CustomerErased":
                customer.IsAnonymized = true;
                break;
            case "ConsentWithdrawn":
                customer.AcceptsMarketing = false;
                break;
            case "Refunded" or "PartlyRefunded":
                var payment = await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id);
                var amount = change == "Refunded" ? 40m : 10m;
                db.Payments.Add(new Payment
                {
                    InvoiceId = invoice.Id,
                    ParentPaymentId = payment.Id,
                    PaymentType = change == "Refunded" ? PaymentType.Refund : PaymentType.PartialRefund,
                    PaymentSuccess = true,
                    Amount = -amount,
                    AmountInStoreCurrency = -amount,
                    CurrencyCode = invoice.CurrencyCode
                });
                break;
            case "Returned" or "PartlyReturned" or "ReturnRejected" or "Exchanged":
                var reason = new ReturnReason { Name = "Other" };
                db.Set<ReturnReason>().Add(reason);
                db.Returns.Add(new Return
                {
                    InvoiceId = invoice.Id,
                    OrderId = order.Id,
                    CustomerId = customer.Id,
                    RmaNumber = "RMA-1",
                    Status = change == "ReturnRejected" ? ReturnStatus.Rejected : ReturnStatus.Completed,
                    ReturnType = change == "Exchanged" ? ReturnType.Exchange : ReturnType.StoreCredit,
                    LineItems =
                    [
                        new ReturnLineItem
                        {
                            OriginalLineItemId = line.Id,
                            QuantityRequested = 2,
                            QuantityReceived = change == "PartlyReturned" ? 1 : 2,
                            ReturnReasonId = reason.Id
                        }
                    ]
                });
                break;
        }

        await db.SaveChangesAsync();
    }

    private async Task SetOrderStatusAsync(Guid orderId, OrderStatus status)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Orders.SingleAsync(o => o.Id == orderId)).Status = status;
        await db.SaveChangesAsync();
    }

    private Task MakeDueAsync(Guid invitationId) =>
        ChangeAsync(invitationId, i => i.ScheduledForUtc = DateTime.UtcNow.AddMinutes(-1));

    private async Task ChangeAsync(Guid invitationId, Action<ReviewInvitation> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.ReviewInvitations.SingleAsync(i => i.Id == invitationId));
        await db.SaveChangesAsync();
    }

    private async Task<ReviewInvitation> ReadAsync(Guid invitationId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ReviewInvitations.AsNoTracking().SingleAsync(i => i.Id == invitationId);
    }

    /// <summary>
    /// One cycle on a server of its own.
    /// </summary>
    private Task RunAsync(
        Func<ReviewInvitationDispatchRequest, Task<ReviewInvitationDispatchResult>> onSend,
        IPaymentService? payments = null,
        Action<MerchelloStoreReviewsSettings>? configureReviews = null) =>
        RunAsync(CreateProviderMock(onSend).Object, payments, configureReviews);

    private async Task RunAsync(
        IReviewProvider provider,
        IPaymentService? payments = null,
        Action<MerchelloStoreReviewsSettings>? configureReviews = null)
    {
        using var sp = BuildScopedProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            provider,
            r =>
            {
                r.SendReminderEmail = true;
                r.ReminderDelayDays = 5;
                configureReviews?.Invoke(r);
            },
            payments);
        await CreateJob(sp.GetRequiredService<IServiceScopeFactory>())
            .ProcessStoreInvitationsAsync(sp, store: null, CancellationToken.None);
    }

    private MerchelloReviewsProvider CreateMerchelloProvider(
        bool hasEnabledEmail,
        Action<ReviewInvitationEmailNotification> onPublish)
    {
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<ReviewInvitationEmailNotification>(), It.IsAny<CancellationToken>()))
            .Callback((ReviewInvitationEmailNotification notification, CancellationToken _) => onPublish(notification))
            .Returns(Task.CompletedTask);
        var emails = new Mock<IEmailConfigurationService>();
        emails
            .Setup(e => e.GetEnabledByTopicAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasEnabledEmail ? [new EmailConfiguration()] : []);

        return new MerchelloReviewsProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            publisher.Object,
            _fixture.GetService<IReviewPhotoService>(),
            new Mock<IMediaUrlResolver>().Object,
            NullLogger<MerchelloReviewsProvider>.Instance,
            _fixture.GetService<IStoreContext>(),
            emails.Object);
    }

    private ServiceProvider BuildScopedProvider(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IReviewProvider provider,
        Action<MerchelloStoreReviewsSettings>? configureReviews = null,
        IPaymentService? payments = null)
    {
        var runtime = new MerchelloStoreRuntimeSettings();
        runtime.Merchello.Store.Name = "Test Store";
        runtime.Merchello.Store.WebsiteUrl = "https://store.example.test";
        runtime.Reviews.Enabled = true;
        runtime.Reviews.EnableReviewInvitations = true;
        configureReviews?.Invoke(runtime.Reviews);

        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtime);

        var providerManagerMock = new Mock<IReviewProviderManager>();
        var setting = new ReviewProviderSetting
        {
            ProviderKey = provider.Metadata.Alias,
            DisplayName = provider.Metadata.DisplayName,
            IsEnabled = true
        };
        providerManagerMock
            .Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredReviewProvider(provider, setting));

        var services = new ServiceCollection();
        services.AddSingleton(scopeProvider);
        services.AddSingleton(settingsMock.Object);
        services.AddSingleton(providerManagerMock.Object);
        services.AddScoped(_ => _fixture.GetService<IStoreContext>());
        if (payments != null)
        {
            services.AddSingleton(payments);
        }

        return services.BuildServiceProvider();
    }

    private static ReviewInvitationJob CreateJob(IServiceScopeFactory scopeFactory)
    {
        var seedState = new Mock<ISeedDataInstallationState>();
        seedState.SetupGet(s => s.IsInstalling).Returns(false);
        var serverRole = new Mock<IServerRoleAccessor>();
        serverRole.SetupGet(r => r.CurrentServerRole).Returns(ServerRole.Single);

        return new ReviewInvitationJob(
            scopeFactory,
            new Mock<IRuntimeState>().Object,
            serverRole.Object,
            NullLogger<ReviewInvitationJob>.Instance,
            seedState.Object);
    }

    private static Mock<IReviewProvider> CreateProviderMock(
        Func<ReviewInvitationDispatchRequest, Task<ReviewInvitationDispatchResult>> onSend,
        bool supportsInvitations = true,
        bool supportsNativeReviews = true)
    {
        var mock = new Mock<IReviewProvider>();
        mock.SetupGet(p => p.Metadata).Returns(new ReviewProviderMetadata
        {
            Alias = "merchello",
            DisplayName = "Merchello Reviews",
            SupportsInvitations = supportsInvitations,
            SupportsNativeReviews = supportsNativeReviews
        });
        mock.Setup(p => p.SendInvitationAsync(It.IsAny<ReviewInvitationDispatchRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ReviewInvitationDispatchRequest req, CancellationToken _) => onSend(req));
        return mock;
    }

    private static string ExtractRawToken(string? submitUrl)
    {
        submitUrl.ShouldNotBeNullOrWhiteSpace();
        const string marker = "/reviews/submit/";
        var idx = submitUrl!.IndexOf(marker, StringComparison.Ordinal);
        idx.ShouldBeGreaterThanOrEqualTo(0);
        return Uri.UnescapeDataString(submitUrl[(idx + marker.Length)..]);
    }

    private sealed class OneShotSqliteBusyInterceptor(Func<DbContext, bool> shouldFault) : SaveChangesInterceptor
    {
        public int FaultsInjected { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FaultsInjected == 0 && eventData.Context != null && shouldFault(eventData.Context))
            {
                FaultsInjected++;
                throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
