using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// S14-01, S14-02, and S14-05 regression coverage for ServiceTestFixture transactional rollback,
/// SQL Server MaxLength parity enforcement, DI-wired GiftCardPurchaseFulfilmentHandler,
/// gift card reload+redeem balance integrity under a stale read, and per-invoice refund serialisation under the cap.
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB39aTestHarnessAndConcurrencyTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB39aTestHarnessAndConcurrencyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S14_02_ServiceTestFixtureScopeProvider_RollsBackUncompletedScopeAndCommitsCompletedScope()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var rolledBackCustomerId = Guid.NewGuid();
        var committedCustomerId = Guid.NewGuid();

        using (var uncompleted = scopeProvider.CreateScope())
        {
            await uncompleted.ExecuteWithContextAsync(async db =>
            {
                db.Customers.Add(new Customer
                {
                    Id = rolledBackCustomerId,
                    Email = "uncompleted-scope@example.test",
                    FirstName = "Rolled",
                    LastName = "Back"
                });
                await db.SaveChangesAsync();
                return true;
            });
            // Intentionally do NOT call uncompleted.Complete()
        }

        using (var completed = scopeProvider.CreateScope())
        {
            await completed.ExecuteWithContextAsync(async db =>
            {
                db.Customers.Add(new Customer
                {
                    Id = committedCustomerId,
                    Email = "completed-scope@example.test",
                    FirstName = "Saved",
                    LastName = "Row"
                });
                await db.SaveChangesAsync();
                return true;
            });
            completed.Complete();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Customers.AnyAsync(c => c.Id == rolledBackCustomerId)).ShouldBeFalse();
        (await verifyDb.Customers.AnyAsync(c => c.Id == committedCustomerId)).ShouldBeTrue();
    }

    [Fact]
    public async Task S14_01_ServiceTestFixture_MaxLengthInterceptor_RejectsOversizedPaymentIdempotencyKey()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 50m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 50m);
        payment.IdempotencyKey = new string('x', 257); // Exceeds PaymentDbMapping.HasMaxLength(256)

        var ex = await Should.ThrowAsync<DbUpdateException>(() => dataBuilder.SaveChangesAsync());
        ex.Message.ShouldContain("truncated");
    }

    [Fact]
    public async Task S14_05_ServiceTestFixture_NotificationPublisher_WiresGiftCardPurchaseFulfilmentHandler()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("gc-di-wired@example.test", "Maya", "Lin");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 75m, customer);
        var order = dataBuilder.CreateOrder(invoice);
        order.LineItems!.Add(new LineItem
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            OrderId = order.Id,
            Name = "$75 Digital Gift Card",
            Sku = "GC-75",
            Quantity = 1,
            Amount = 75m,
            LineItemType = LineItemType.GiftCard
        });
        var payment = dataBuilder.CreatePayment(invoice, amount: 75m);
        payment.PaymentSuccess = true;
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var publisher = _fixture.GetService<IMerchelloNotificationPublisher>();
        await publisher.PublishAsync(new PaymentCreatedNotification(payment));
        // Duplicate notification must remain idempotent
        await publisher.PublishAsync(new PaymentCapturedNotification(payment, 75m));

        var giftCardService = _fixture.GetService<IGiftCardService>();
        var issued = await giftCardService.GetGiftCardsBySourceInvoiceAsync(invoice.Id);
        issued.Count.ShouldBe(1);
        issued[0].InitialBalance.ShouldBe(75m);
        issued[0].Status.ShouldBe(GiftCardStatus.Active);
    }

    [Fact]
    public async Task S14_05_GiftCardService_ConcurrentReloadAndRedeem_PreservesExactFinalBalance()
    {
        // Parallel Task.Run callers cannot produce a lost update here: the harness opens each scope's SQLite
        // transaction eagerly, so the callers are fully serialised and the old form of this test passed even with
        // the card locks and the ConcurrencyStamp retry removed. A lost update needs another writer to commit
        // between this call's load and its save. A competing write issued on the same connection inside the save
        // would be rolled back together with the failed attempt (leaving the same final balance with or without the
        // stamp check), so the competitor commits first through its own connection and the service's first tracked
        // load is handed the pre-competitor snapshot (balance + stamp): exactly what a stale read observes.
        var staleRead = new StaleGiftCardReadInterceptor();
        var giftCardService = new GiftCardService(
            InterceptedScopeProviderFactory.Create(_fixture, staleRead),
            _fixture.GetService<GiftCardFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<GiftCardService>.Instance);

        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 100m,
            CurrencyCode = "USD",
            CardType = GiftCardType.Digital,
            IsReloadable = true,
            ActivateImmediately = true,
            RecipientEmail = "concurrent-gc@example.test"
        });
        created.Success.ShouldBeTrue();
        var card = created.ResultObject!;

        // Redeem 15 while a competing redemption of 15 commits between this call's load and its save: 100 - 15 - 15
        await CommitCompetingBalanceChangeAndArmStaleReadAsync(staleRead, card.Id, -15m);
        var redeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Amount = 15m,
            CurrencyCode = "USD",
            InvoiceId = Guid.NewGuid(),
            TransactionReference = "redeem-after-stale-read"
        });
        redeem.Success.ShouldBeTrue(redeem.ErrorMessage);
        staleRead.StaleLoadsServed.ShouldBe(1);
        staleRead.TrackedLoadsSinceArmed.ShouldBe(2, "The stale save must fail its ConcurrencyStamp check and retry on fresh data.");
        (await ReadCommittedBalanceAsync(card.Id)).ShouldBe(70m);

        // Reload 25 while a competing reload of 25 commits between this call's load and its save: 70 + 25 + 25
        await CommitCompetingBalanceChangeAndArmStaleReadAsync(staleRead, card.Id, 25m);
        var reload = await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = card.Id,
            Amount = 25m,
            Description = "Reload after stale read",
            TransactionReference = "reload-after-stale-read"
        });
        reload.Success.ShouldBeTrue(reload.Messages.FirstOrDefault()?.Message);
        staleRead.StaleLoadsServed.ShouldBe(2);
        staleRead.TrackedLoadsSinceArmed.ShouldBe(2, "The stale save must fail its ConcurrencyStamp check and retry on fresh data.");
        (await ReadCommittedBalanceAsync(card.Id)).ShouldBe(120m);
    }

    private async Task CommitCompetingBalanceChangeAndArmStaleReadAsync(
        StaleGiftCardReadInterceptor staleRead,
        Guid cardId,
        decimal competingDelta)
    {
        await using var competitorDb = _fixture.CreateDbContext();
        var row = await competitorDb.GiftCards.SingleAsync(g => g.Id == cardId);
        staleRead.Arm(cardId, row.CurrentBalance, row.ConcurrencyStamp);
        row.CurrentBalance += competingDelta;
        // S14-09: Do NOT rotate ConcurrencyStamp manually — MerchelloDbContext.UpdateConcurrencyTokens() must auto-rotate it.
        await competitorDb.SaveChangesAsync();
    }

    private async Task<decimal> ReadCommittedBalanceAsync(Guid cardId)
    {
        await using var verifyDb = _fixture.CreateDbContext();
        return (await verifyDb.GiftCards.AsNoTracking().SingleAsync(g => g.Id == cardId)).CurrentBalance;
    }

    [Fact]
    public async Task S14_05_PaymentService_RefundWaitsForInFlightGatewayRefund_AndCumulativeCapCoversBoth()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 200m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment1 = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment1.PaymentProviderAlias = "manual";
        payment1.PaymentSuccess = true;
        var payment2 = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment2.PaymentProviderAlias = "manual";
        payment2.PaymentSuccess = true;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var authOptions = new MerchelloAuthorizationOptions { EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce };
        var authMonitorMock = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        authMonitorMock.SetupGet(m => m.CurrentValue).Returns(authOptions);

        var cappedUser = CreateCappedUser("cap:100|invoice");
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var permissionEvaluator = new MerchelloPermissionEvaluator(authMonitorMock.Object);
        var refundAuth = new RefundAuthorizationService(
            scopeProvider,
            permissionEvaluator,
            currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            authMonitorMock.Object,
            NullLogger<RefundAuthorizationService>.Instance);

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "manual",
            DisplayName = "Manual",
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        var gatewayEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGateway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCalls = 0;
        providerMock
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (RefundRequest req, CancellationToken _) =>
            {
                Interlocked.Increment(ref providerCalls);
                gatewayEntered.TrySetResult();
                await releaseGateway.Task;
                return RefundResult.Successful($"gw_ref_{Guid.NewGuid():N}", req.Amount ?? 0m);
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("manual", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, null));

        var paymentService = new PaymentService(
            providerManagerMock.Object,
            scopeProvider,
            new PaymentFactory(currencyService),
            currencyService,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance,
            refundAuthorizationService: refundAuth);

        // Refund 1 ($70 gateway refund on payment1) blocks INSIDE the provider while holding the invoice's payment lock.
        // The refund row is only written after the provider returns, so the cumulative cap of a refund that ran
        // alongside it could not see it: only the per-invoice lock makes the $100 cap hold across both refunds.
        var gatewayTask = Task.Run(() => paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment1.Id,
            Amount = 70m,
            Reason = "Gateway partial refund",
            AuthorizingUser = cappedUser
        }));
        Task<CrudResult<Payment>> manualTask;
        try
        {
            await gatewayEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            InvoicePaymentLocks.GetLock(invoice.Id).CurrentCount.ShouldBe(0, "Refund 1 must hold the invoice lock while inside the provider.");

            // Refund 2 ($70 manual refund on payment2) is started inline. Its SQLite work completes synchronously, so
            // unless it is parked behind refund 1's lock it runs to completion (cap check included) before this returns.
            manualTask = paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
            {
                PaymentId = payment2.Id,
                Amount = 70m,
                Reason = "Manual partial refund",
                AuthorizingUser = cappedUser
            });
            manualTask.IsCompleted.ShouldBeFalse("Refund 2 must wait for the in-flight refund on the same invoice.");
            providerCalls.ShouldBe(1);
        }
        finally
        {
            // Never leave refund 1 parked inside the provider, holding the invoice lock, when an assertion above fails.
            releaseGateway.TrySetResult();
        }

        var gatewayResult = await gatewayTask;
        var manualResult = await manualTask;

        gatewayResult.Success.ShouldBeTrue(gatewayResult.Messages.FirstOrDefault()?.Message);
        manualResult.Success.ShouldBeFalse("Once refund 1 committed $70, a further $70 exceeds the $100 cumulative per-invoice cap.");
        providerCalls.ShouldBe(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var totalRefunded = (await verifyDb.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id &&
                        (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                        p.PaymentSuccess)
            .Select(p => p.Amount)
            .ToListAsync())
            .Sum(Math.Abs);
        totalRefunded.ShouldBe(70m);
    }

    /// <summary>
    /// Once armed, hands the next TRACKED load of the card the snapshot taken before a competitor committed, so the
    /// service computes from (and saves against) stale balance and ConcurrencyStamp values.
    /// </summary>
    private sealed class StaleGiftCardReadInterceptor : IMaterializationInterceptor
    {
        private Guid? _armedCardId;
        private Guid? _watchedCardId;
        private decimal _staleBalance;
        private string? _staleStamp;

        public int StaleLoadsServed { get; private set; }

        public int TrackedLoadsSinceArmed { get; private set; }

        public void Arm(Guid cardId, decimal staleBalance, string? staleStamp)
        {
            _armedCardId = cardId;
            _watchedCardId = cardId;
            _staleBalance = staleBalance;
            _staleStamp = staleStamp;
            TrackedLoadsSinceArmed = 0;
        }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is not GiftCard card ||
                card.Id != _watchedCardId ||
                materializationData.QueryTrackingBehavior != QueryTrackingBehavior.TrackAll)
            {
                return entity;
            }

            TrackedLoadsSinceArmed++;
            if (_armedCardId == card.Id)
            {
                _armedCardId = null;
                card.CurrentBalance = _staleBalance;
                card.ConcurrencyStamp = _staleStamp;
                StaleLoadsServed++;
            }

            return entity;
        }
    }

    private static IUser CreateCappedUser(string capToken)
    {
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.SetupGet(g => g.Alias).Returns("support");
        groupMock.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund],
            StringComparer.OrdinalIgnoreCase));
        groupMock.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>
        {
            new MerchelloRefundCapGranularPermission { Permission = capToken }
        });

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Name).Returns("Capped Agent");
        userMock.SetupGet(u => u.Username).Returns("capped-agent");
        userMock.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        userMock.SetupGet(u => u.Groups).Returns([groupMock.Object]);
        return userMock.Object;
    }
}
