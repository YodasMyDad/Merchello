using Merchello.Core.Data;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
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
        persisted.TokenHash.ShouldBe(ReviewFactory.ComputeTokenHash(reminderRawToken));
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

    private ServiceProvider BuildScopedProvider(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IReviewProvider provider,
        Action<MerchelloStoreReviewsSettings>? configureReviews = null)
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
