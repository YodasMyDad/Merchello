using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Persistence.Sqlite.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Regression tests for Phase 4 live-trace findings:
/// 1. HandleReturn ownership fallback when webhook settles and deletes the Basket row before browser return.
/// 2. GiftCardService.ProcessExpirationsAsync avoiding SQLite <c>ef_compare</c> decimal SQL predicates under wrapped connections.
/// </summary>
public class CheckoutReturnOwnershipAndGiftCardSqliteTests
{
    [Fact]
    public async Task ValidateReturnOwnershipAsync_WhenWebhookDeletedBasket_AuthorizesViaSettledBasketCookie()
    {
        var basketId = Guid.NewGuid();
        var invoice = new Invoice { Id = Guid.NewGuid(), BasketId = basketId };

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Core.Constants.Cookies.BasketId}={basketId}";

        var sessionMock = new Mock<ICheckoutSessionService>();
        sessionMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession { BasketId = basketId, InvoiceId = invoice.Id });

        var guard = CreateGuardService(httpContext, sessionMock.Object);

        var authorized = await guard.ValidateReturnOwnershipAsync(invoice);

        authorized.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateReturnOwnershipAsync_WhenWebhookDeletedBasketAndSessionExpired_AuthorizesViaMatchingBasketCookie()
    {
        var basketId = Guid.NewGuid();
        var invoice = new Invoice { Id = Guid.NewGuid(), BasketId = basketId };

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Core.Constants.Cookies.BasketId}={basketId}";

        var sessionMock = new Mock<ICheckoutSessionService>();
        sessionMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession { BasketId = basketId, InvoiceId = null });

        var guard = CreateGuardService(httpContext, sessionMock.Object);

        var authorized = await guard.ValidateReturnOwnershipAsync(invoice);

        authorized.ShouldBeTrue();
    }

    /// <summary>Orders from before 2.5.0, or from before the shop's store had its row, have no store.</summary>
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public async Task ValidateReturnOwnershipAsync_OrderWithoutStore_BelongsToTheDefaultStoreOnly(
        bool isDefaultStore,
        bool? isOrderOfThisStore,
        bool isAccepted)
    {
        var activeStoreId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            BasketId = Guid.NewGuid(),
            StoreId = isOrderOfThisStore == null ? null : isOrderOfThisStore.Value ? activeStoreId : Guid.NewGuid()
        };
        var storeContext = new StoreContext();
        using var store = storeContext.BeginScope(activeStoreId, isDefaultStore ? "default" : "outlet", isDefaultStore);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie =
            $"{StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext)}={invoice.BasketId}";

        var guard = CreateGuardService(httpContext, storeContext: storeContext);

        (await guard.ValidateReturnOwnershipAsync(invoice)).ShouldBe(isAccepted);
    }

    [Fact]
    public async Task ValidateReturnOwnershipAsync_WhenBasketCookieMissing_AuthorizesViaActiveHttpSession_AndFailsClosedWithoutSessionFeature()
    {
        var basketId = Guid.NewGuid();
        var invoice = new Invoice { Id = Guid.NewGuid(), BasketId = basketId };

        var sessionMock = new Mock<ICheckoutSessionService>();
        sessionMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession { BasketId = basketId, InvoiceId = invoice.Id });

        // With active HTTP Session middleware -> authorized
        var httpContextWithSession = new DefaultHttpContext();
        httpContextWithSession.Features.Set<ISessionFeature>(new FakeSessionFeature(new FakeSession()));
        var guardWithSession = CreateGuardService(httpContextWithSession, sessionMock.Object);
        (await guardWithSession.ValidateReturnOwnershipAsync(invoice)).ShouldBeTrue();

        // Without HTTP Session middleware (stateless request, no cookies, no auth) -> must fail closed!
        var httpContextWithoutSession = new DefaultHttpContext();
        var guardWithoutSession = CreateGuardService(httpContextWithoutSession, sessionMock.Object);
        (await guardWithoutSession.ValidateReturnOwnershipAsync(invoice)).ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateReturnOwnershipAsync_WhenConfirmationTokenCookieValid_AuthorizesReturnReload()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), BasketId = Guid.NewGuid() };
        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.ReturnOwnership");
        var validToken = ConfirmationTokenHelper.CreateToken(dataProtection, invoice.Id);

        var httpContextValid = new DefaultHttpContext();
        httpContextValid.Request.Headers.Cookie = $"{Core.Constants.Cookies.ConfirmationToken}={validToken}";
        var guardValid = CreateGuardService(httpContextValid, dataProtectionProvider: dataProtection);
        (await guardValid.ValidateReturnOwnershipAsync(invoice)).ShouldBeTrue();

        var httpContextInvalid = new DefaultHttpContext();
        httpContextInvalid.Request.Headers.Cookie = $"{Core.Constants.Cookies.ConfirmationToken}=ct1:tampered";
        var guardInvalid = CreateGuardService(httpContextInvalid, dataProtectionProvider: dataProtection);
        (await guardInvalid.ValidateReturnOwnershipAsync(invoice)).ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateReturnOwnershipAsync_WhenCookiesAbsent_AuthorizesViaMatchingStripeClientSecretProof_AndRejectsTamperedSecret()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), BasketId = Guid.NewGuid() };
        var paymentIntentId = $"pi_test_{Guid.NewGuid():N}";
        var validSecret = $"{paymentIntentId}_secret_validproof123456";

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.GetPaymentsForInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, TransactionId = paymentIntentId, PaymentSuccess = true }]);

        // Valid Stripe payment_intent + payment_intent_client_secret matching recorded payment and session proof
        var validContext = new DefaultHttpContext();
        validContext.Request.QueryString = new QueryString(
            $"?invoiceId={invoice.Id}&provider=stripe&payment_intent={paymentIntentId}&payment_intent_client_secret={validSecret}");
        var validGuard = CreateGuardService(validContext, paymentService: paymentServiceMock.Object);
        validGuard.RecordPaymentSessionReturnProof(invoice.Id, paymentIntentId, validSecret);
        (await validGuard.ValidateReturnOwnershipAsync(invoice)).ShouldBeTrue();

        // Tampered client_secret must be rejected even if payment_intent matches
        var tamperedContext = new DefaultHttpContext();
        tamperedContext.Request.QueryString = new QueryString(
            $"?invoiceId={invoice.Id}&provider=stripe&payment_intent={paymentIntentId}&payment_intent_client_secret={paymentIntentId}_secret_wrong");
        var tamperedGuard = CreateGuardService(tamperedContext, paymentService: paymentServiceMock.Object);
        (await tamperedGuard.ValidateReturnOwnershipAsync(invoice)).ShouldBeFalse();
    }

    [Fact]
    public async Task GiftCardService_ProcessExpirationsAsync_OnWrappedSqliteConnection_DoesNotFailWithEfCompare()
    {
        await using var rawConnection = new SqliteConnection("Data Source=:memory:");
        await rawConnection.OpenAsync();

        // Create schema and seed rows on the raw connection first
        var now = DateTime.UtcNow;
        var expiredCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-EXPIRED-001",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 25m,
            Status = GiftCardStatus.Active,
            ExpirationDate = now.AddDays(-1),
            DateCreated = now.AddDays(-30),
            DateUpdated = now.AddDays(-30)
        };
        var expiringPositiveCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-WARN-POS-001",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 15m,
            Status = GiftCardStatus.Active,
            ExpirationDate = now.AddDays(3),
            DateCreated = now.AddDays(-30),
            DateUpdated = now.AddDays(-30)
        };
        var expiringZeroCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-WARN-ZERO-001",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 0m,
            Status = GiftCardStatus.Active,
            ExpirationDate = now.AddDays(3),
            DateCreated = now.AddDays(-30),
            DateUpdated = now.AddDays(-30)
        };

        var seedOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(rawConnection)
            .Options;
        await using (var seedDb = new MerchelloDbContext(seedOptions))
        {
            await seedDb.Database.EnsureCreatedAsync();
            seedDb.GiftCards.AddRange(expiredCard, expiringPositiveCard, expiringZeroCard);
            await seedDb.SaveChangesAsync();
        }

        // Now open a DbContext on a wrapped DbConnection (like MiniProfiler's ProfiledDbConnection)
        // where EF Core does NOT register custom SQLite scalar functions like ef_compare, AND verify no SQL emits ef_compare.
        var sqlCapture = new SqlCaptureInterceptor();
        await using var wrappedConnection = new NonSqliteWrapperConnection(rawConnection);
        var wrappedOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(wrappedConnection)
            .AddInterceptors(sqlCapture)
            .Options;
        await using var db = new MerchelloDbContext(wrappedOptions);

        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock.Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<(List<Guid>, List<Guid>)>>>()))
                    .Returns<Func<MerchelloDbContext, Task<(List<Guid>, List<Guid>)>>>(fn => fn(db));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
                    .Returns<Func<MerchelloDbContext, Task<bool>>>(fn => fn(db));
                scopeMock.Setup(s => s.Complete()).Returns(true);
                return scopeMock.Object;
            });

        var currencyMock = new Mock<ICurrencyService>();
        currencyMock.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns<decimal, string>((amount, _) => Math.Round(amount, 2, MidpointRounding.AwayFromZero));

        var sut = new GiftCardService(
            scopeProviderMock.Object,
            new GiftCardFactory(),
            currencyMock.Object,
            new Mock<IMerchelloNotificationPublisher>().Object,
            Options.Create(new MerchelloSettings()),
            NullLogger<GiftCardService>.Instance);

        var expiredCount = await sut.ProcessExpirationsAsync(expiringWarningDays: 7);

        expiredCount.ShouldBe(1);
        sqlCapture.SqlStatements.ShouldNotContain(sql => sql.Contains("ef_compare", StringComparison.OrdinalIgnoreCase));

        var reloadedExpired = await db.GiftCards.AsNoTracking().FirstAsync(g => g.Id == expiredCard.Id);
        reloadedExpired.Status.ShouldBe(GiftCardStatus.Expired);
        reloadedExpired.CurrentBalance.ShouldBe(0m);

        var reloadedWarnPos = await db.GiftCards.AsNoTracking().FirstAsync(g => g.Id == expiringPositiveCard.Id);
        reloadedWarnPos.ExtendedData.ContainsKey("ExpiryWarningSentUtc").ShouldBeTrue();

        var reloadedWarnZero = await db.GiftCards.AsNoTracking().FirstAsync(g => g.Id == expiringZeroCard.Id);
        reloadedWarnZero.ExtendedData.ContainsKey("ExpiryWarningSentUtc").ShouldBeFalse();
    }

    private static CheckoutPaymentGuardService CreateGuardService(
        HttpContext httpContext,
        ICheckoutSessionService? checkoutSessionService = null,
        IPaymentService? paymentService = null,
        IDataProtectionProvider? dataProtectionProvider = null,
        IStoreContext? storeContext = null)
    {
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        var httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        httpContextAccessorMock.Setup(a => a.HttpContext).Returns(httpContext);

        return new CheckoutPaymentGuardService(
            paymentService ?? new Mock<IPaymentService>().Object,
            checkoutServiceMock.Object,
            checkoutSessionService ?? new Mock<ICheckoutSessionService>().Object,
            new Mock<ICustomerService>().Object,
            new Mock<IPostPurchaseUpsellService>().Object,
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            new Mock<IMemberManager>().Object,
            httpContextAccessorMock.Object,
            NullLogger<CheckoutPaymentGuardService>.Instance,
            dataProtectionProvider: dataProtectionProvider,
            storeContext: storeContext);
    }

    private sealed class FakeSessionFeature(ISession session) : ISessionFeature
    {
        public ISession Session { get; set; } = session;
    }

    private sealed class FakeSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = [];
        public bool IsAvailable => true;
        public string Id => "test-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value) => _store[key] = value;
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<string> SqlStatements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            SqlStatements.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class NonSqliteWrapperConnection(SqliteConnection inner) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value; }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => new WrapperTransaction(this, inner.BeginTransaction(isolationLevel));
        protected override DbCommand CreateDbCommand() => new WrapperCommand(this, inner.CreateCommand());

        private sealed class WrapperTransaction(NonSqliteWrapperConnection conn, DbTransaction innerTx) : DbTransaction
        {
            public DbTransaction Inner => innerTx;
            public override IsolationLevel IsolationLevel => innerTx.IsolationLevel;
            protected override DbConnection DbConnection => conn;
            public override void Commit() => innerTx.Commit();
            public override void Rollback() => innerTx.Rollback();
            protected override void Dispose(bool disposing) { if (disposing) innerTx.Dispose(); base.Dispose(disposing); }
        }

        private sealed class WrapperCommand(NonSqliteWrapperConnection conn, DbCommand innerCmd) : DbCommand
        {
            [AllowNull]
            public override string CommandText { get => innerCmd.CommandText; set => innerCmd.CommandText = value; }
            public override int CommandTimeout { get => innerCmd.CommandTimeout; set => innerCmd.CommandTimeout = value; }
            public override CommandType CommandType { get => innerCmd.CommandType; set => innerCmd.CommandType = value; }
            public override bool DesignTimeVisible { get => innerCmd.DesignTimeVisible; set => innerCmd.DesignTimeVisible = value; }
            public override UpdateRowSource UpdatedRowSource { get => innerCmd.UpdatedRowSource; set => innerCmd.UpdatedRowSource = value; }
            protected override DbConnection? DbConnection { get => conn; set { } }
            protected override DbParameterCollection DbParameterCollection => innerCmd.Parameters;
            protected override DbTransaction? DbTransaction
            {
                get => innerCmd.Transaction;
                set => innerCmd.Transaction = value is WrapperTransaction wt ? wt.Inner : value;
            }
            public override void Cancel() => innerCmd.Cancel();
            public override int ExecuteNonQuery() => innerCmd.ExecuteNonQuery();
            public override object? ExecuteScalar() => innerCmd.ExecuteScalar();
            public override void Prepare() => innerCmd.Prepare();
            protected override DbParameter CreateDbParameter() => innerCmd.CreateParameter();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => innerCmd.ExecuteReader(behavior);
        }
    }
}
