using System.Collections.Concurrent;
using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Tests.Tax.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax.Services;

[Collection("Integration Tests")]
public class TaxTransactionRetryJobTests : IClassFixture<ServiceTestFixture>, IAsyncDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly ServiceProvider _services;
    private readonly RecordingProvider _provider = new();
    private readonly Dictionary<string, string?> _keyValues = [];
    private readonly List<Guid?> _activeStores = [];
    private readonly Mock<ITaxProviderManager> _providerManager = new();
    private bool _isProviderAvailable = true;
    private bool _areSettingsUnreadable;
    private Func<Task>? _whileTheRetryRuns;

    public TaxTransactionRetryJobTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _providerManager
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _activeStores.Add(fixture.GetService<IStoreContext>().CurrentStoreId);
                return !_isProviderAvailable
                    ? []
                    : (IReadOnlyCollection<RegisteredTaxProvider>)
                    [
                        Register(_provider),
                        Register(new TestTaxProvider())
                    ];
            });
        _services = CreateServices().BuildServiceProvider();

        RegisteredTaxProvider Register(ITaxProvider provider) => new(
            provider,
            new TaxProviderSetting
            {
                ProviderKey = provider.Metadata.Alias,
                IsEnabled = true,
                HasUnreadableConfiguration = _areSettingsUnreadable
            },
            configuration: null);
    }

    private IServiceCollection CreateServices()
    {
        var keyValues = new Mock<IKeyValueService>();
        keyValues.Setup(x => x.GetValue(It.IsAny<string>())).Returns((string key) => _keyValues.GetValueOrDefault(key));
        keyValues.Setup(x => x.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) => _keyValues[key] = value);
        return new ServiceCollection()
            .AddSingleton(CreateInvoiceService(_fixture.GetService<IInvoiceService>()))
            .AddSingleton(_fixture.GetService<IPaymentService>())
            .AddSingleton(_fixture.GetService<ICurrencyService>())
            .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
            .AddSingleton(_providerManager.Object)
            .AddSingleton(keyValues.Object)
            .AddSingleton<ILogger<TaxTransactionLifecycleHandler>>(NullLogger<TaxTransactionLifecycleHandler>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SaleNotRecorded_IsMarkedAndSentAgainWhenDue()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;

        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);

        var failed = await LoadAsync(invoice.Id);
        IsFlagged(failed).ShouldBeTrue();
        TaxTransactionRetrySchedule.GetRetryAtUtc(failed.ExtendedData)!.Value.ShouldBeInRange(DateTime.UtcNow, DateTime.UtcNow.AddMinutes(6));
        failed.Notes!.Last().VisibleToCustomer.ShouldBeFalse();
        failed.Notes!.Last().Description!.ShouldContain("did not record this sale");

        await RunJobAsync();
        _provider.Calls.ShouldBe(["commit"], "the time of the next attempt has not come");

        await MakeDueAsync(invoice.Id);
        await RunJobAsync();
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit"]);
        var recorded = await LoadAsync(invoice.Id);
        IsFlagged(recorded).ShouldBeFalse();
        TaxTransactionRetrySchedule.IsPending(recorded.ExtendedData).ShouldBeFalse();
        recorded.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc);
    }

    [Fact]
    public async Task OrderOnHold_PartlyRefundedBeforeRelease_RecordsTheSaleAndThenTheRefund()
    {
        var invoice = await SeedAsync(OrderStatus.OnHold);
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        var refund = await AddRefundAsync(invoice.Id, 22m);
        await handler.HandleAsync(new PaymentRefundedNotification(invoice.Payments!.Single(), refund), CancellationToken.None);
        _provider.Calls.ShouldBeEmpty();

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id)).Status = OrderStatus.Processing;
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        await handler.HandleAsync(
            new OrderStatusChangedNotification(invoice.Orders!.Single(), OrderStatus.OnHold, OrderStatus.Processing),
            CancellationToken.None);

        _provider.Calls.ShouldBe(["commit", "refund 22"]);
    }

    [Fact]
    public async Task RefundsWhileTheSaleIsNotRecorded_AreSentAfterTheSaleInTheirOrder()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        foreach (var amount in new[] { 22m, 88m })
        {
            var refund = await AddRefundAsync(invoice.Id, amount);
            await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        }

        _provider.Calls.ShouldBe(["commit"]);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit", "refund 22", "refund 88"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task RefundNotRecorded_IsSentAgainWithoutTheSale()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        _provider.FailuresLeft = 1;
        var refund = await AddRefundAsync(invoice.Id, 110m);
        await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeTrue();

        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "refund 110", "refund 110"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task CancellationNotRecorded_IsSentAgain()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).IsCancelled = true;
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        _provider.FailuresLeft = 1;
        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Test", 1), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "void", "void"]);
        var voided = await LoadAsync(invoice.Id);
        IsFlagged(voided).ShouldBeFalse();
        voided.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc);
    }

    [Fact]
    public async Task ChangedAmountsNotRecordedAfterTheVoid_AreSentAgainWithoutASecondVoid()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await ChangeAsync(invoice.Id, data => data[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "calculation-2");
        _provider.FailOn = "commit";
        _provider.FailuresLeft = 1;

        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
            CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "void", "commit", "commit"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task ProviderKeepsFailing_StopsAfterTheLastAttemptAndTellsStaff()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = int.MaxValue;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);

        for (var i = 0; i < TaxTransactionRetrySchedule.MaxAttempts + 2; i++)
        {
            await MakeDueAsync(invoice.Id);
            await RunJobAsync();
        }

        _provider.Calls.Count.ShouldBe(TaxTransactionRetrySchedule.MaxAttempts);
        var givenUp = await LoadAsync(invoice.Id);
        IsFlagged(givenUp).ShouldBeTrue();
        TaxTransactionRetrySchedule.IsPending(givenUp.ExtendedData).ShouldBeFalse();
        givenUp.Notes!.Last().Description!.ShouldContain("has stopped trying");
    }

    /// <summary>Nobody knows whether the provider has the sale, so nothing else may be sent before that is known.</summary>
    [Fact]
    public async Task NoAnswerAtAll_TellsStaffWhatToLookFor_AndALaterChangeAsksAgain()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = TaxTransactionRetrySchedule.MaxAttempts;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        for (var i = 1; i < TaxTransactionRetrySchedule.MaxAttempts; i++)
        {
            await MakeDueAsync(invoice.Id);
            await RunJobAsync();
        }

        var givenUp = await LoadAsync(invoice.Id);
        TaxTransactionRetrySchedule.IsPending(givenUp.ExtendedData).ShouldBeFalse();
        var note = givenUp.Notes!.Last().Description!;
        note.ShouldContain($"a sale of 110.00 USD with 10.00 USD tax, reference {invoice.InvoiceNumber} or calculation-1");
        givenUp.Notes!.ShouldNotContain(n => n.Description!.Contains("Nothing is left to send"));

        _provider.Calls.Clear();
        var refund = await AddRefundAsync(invoice.Id, 22m);
        await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        _provider.Calls.ShouldBeEmpty();
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "refund 22"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmountsChangedBeforeTheRetry_OnlyARefusedSaleIsReplacedByTheNewOne(bool isRefused)
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        _provider.IsRefusal = isRefused;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await LowerTo66Async(invoice.Id);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.SaleTotals.ShouldBe(isRefused ? [110m, 66m] : [110m, 110m, 66m]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    /// <summary>A server can stop before the answer comes. The next one must find the request.</summary>
    [Fact]
    public async Task WhileTheProviderWorks_TheRequestIsStoredWithoutTheCustomer()
    {
        var invoice = await SeedAsync();
        Invoice? during = null;
        _provider.WhileAnswering = async () => during = await LoadAsync(invoice.Id);

        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);

        var request = TaxProviderLedger.GetOpenRequest(during!.ExtendedData)!;
        (request.Kind, request.TransactionId, request.Sale!.Covered, request.Sale.Tax).ShouldBe((TaxProviderRequestKind.Sale, "calculation-1", 110m, 10m));
        TaxTransactionRetrySchedule.GetRetryAtUtc(during.ExtendedData)!.Value.ShouldBeInRange(DateTime.UtcNow, DateTime.UtcNow.AddMinutes(6));
        var stored = during.ExtendedData[TaxLifecycleExtendedDataKeys.OpenRequest].ToString()!;
        stored.ShouldNotContain(invoice.BillingAddress.Email!);
        stored.ShouldNotContain(invoice.ShippingAddress.AddressOne!);

        var after = await LoadAsync(invoice.Id);
        after.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.OpenRequest);
        TaxTransactionRetrySchedule.IsPending(after.ExtendedData).ShouldBeFalse();
    }

    [Fact]
    public async Task RefundAfterTheCancellation_IsNotSent()
    {
        var invoice = await SeedAsync();
        await ChangeAsync(invoice.Id, data =>
        {
            data[Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc] = DateTime.UtcNow.ToString("O");
            data[Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc] = DateTime.UtcNow.ToString("O");
        });
        var refund = await AddRefundAsync(invoice.Id, 110m);

        await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        _provider.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("manual", 110)]
    [InlineData("recording", 50)]
    public async Task FailureOfASaleThatIsNotDue_MarksNothing(string providerAlias, int paid)
    {
        var invoice = await SeedAsync(paid: paid);
        await ChangeAsync(invoice.Id, data => data[Constants.ExtendedDataKeys.TaxProviderAlias] = providerAlias);
        _provider.FailuresLeft = int.MaxValue;
        var refund = await AddRefundAsync(invoice.Id, 10m);

        await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task CancelledWhileTheRetrySendsTheSale_TheCancellationIsNotLost()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        _whileTheRetryRuns = async () =>
        {
            await CancelAsync(invoice.Id);
            await CreateHandler().HandleAsync(new InvoiceCancelledNotification(invoice, "Test", 1), CancellationToken.None);
        };

        await RunJobAsync();
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit", "void"]);
    }

    [Fact]
    public async Task OrderOnHoldAfterAFailedChange_TheChangeIsStillSentLater()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await ChangeAsync(invoice.Id, data => data[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "calculation-2");
        _provider.FailuresLeft = 1;
        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
            CancellationToken.None);
        TaxTransactionRetrySchedule.IsPending((await LoadAsync(invoice.Id)).ExtendedData).ShouldBeTrue();

        await SetOrderStatusAsync(invoice.Id, OrderStatus.OnHold);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();
        await SetOrderStatusAsync(invoice.Id, OrderStatus.Processing);
        await CreateHandler().HandleAsync(
            new OrderStatusChangedNotification(invoice.Orders!.Single(), OrderStatus.OnHold, OrderStatus.Processing),
            CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "void", "void", "commit"]);
    }

    [Fact]
    public async Task ProviderSwitchedOffDuringTheRetry_StaffAreNotToldThatNothingIsLeft()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        _isProviderAvailable = false;
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();
        _isProviderAvailable = true;

        var after = await LoadAsync(invoice.Id);
        after.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc);
        IsFlagged(after).ShouldBeTrue("the sale is still missing at the provider");
        after.Notes!.ShouldNotContain(n => n.Description!.Contains("Nothing is left to send"));
    }

    [Fact]
    public async Task SaleNeverRecorded_PartlyRefundedAndCancelled_SendsNoCreditForIt()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        var refund = await AddRefundAsync(invoice.Id, 22m);
        await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        await CancelAsync(invoice.Id);
        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Test", 1), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        // Nobody knows whether the provider has the sale. Once it surely has, the whole sale is taken back at once.
        _provider.Calls.ShouldBe(["commit", "commit", "void"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    /// <summary>The changed sale already holds the lower amount, so the refund of the difference must not lower it again.</summary>
    [Fact]
    public async Task LoweredAndTheDifferenceRefunded_IsNotTakenOffTwice()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await LowerTo66Async(invoice.Id);
        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
            CancellationToken.None);
        _provider.Calls.ShouldBe(["commit", "void", "commit"]);
        var refund = await AddRefundAsync(invoice.Id, 44m);
        await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        _provider.Calls.ShouldBe(["commit", "void", "commit"]);

        // The next refund does lower the sale, and the cancellation takes back what is left of it
        var second = await AddRefundAsync(invoice.Id, 22m);
        await handler.HandleAsync(new PaymentRefundedNotification(second, second), CancellationToken.None);
        await CancelAsync(invoice.Id);
        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Test", 1), CancellationToken.None);

        _provider.Calls.ShouldBe(["commit", "void", "commit", "refund 22", "refund 44"]);
    }

    [Fact]
    public async Task RefundedWhileTheRetrySendsTheSale_TheRefundIsNotLost()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        _provider.WhileAnswering = async () =>
        {
            // The handler waits for the invoice, so the refund is only in the database here
            await AddRefundAsync(invoice.Id, 22m);
        };

        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit", "refund 22"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task OrderChangesAfterEverythingWasSent_TheMarkStaysUntilThatIsSentToo()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        _whileTheRetryRuns = async () =>
        {
            var refund = await AddRefundAsync(invoice.Id, 22m);
            await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        };

        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit", "refund 22"]);
        (await LoadAsync(invoice.Id)).Notes!.Count(n => n.Description!.Contains("Nothing is left to send")).ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NothingCanBeSentNow_KeepsTheMarkWithoutUsingUpAttempts(bool isOnHold)
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        _provider.IsRefusal = isOnHold;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await SetOrderStatusAsync(invoice.Id, isOnHold ? OrderStatus.OnHold : OrderStatus.Processing);
        _isProviderAvailable = isOnHold;

        for (var run = 0; run <= TaxTransactionRetrySchedule.MaxAttempts; run++)
        {
            await MakeDueAsync(invoice.Id);
            await RunJobAsync();
        }

        _provider.Calls.ShouldBe(["commit"]);
        var waiting = await LoadAsync(invoice.Id);
        IsFlagged(waiting).ShouldBeTrue();
        TaxTransactionRetrySchedule.GetRetryAtUtc(waiting.ExtendedData)!.Value.ShouldBeGreaterThan(DateTime.UtcNow);
        waiting.Notes!.Count(n => n.Description!.Contains("did not record")).ShouldBe(1);
        waiting.Notes!.Count(n => n.Description!.Contains("could not be used")).ShouldBe(isOnHold ? 0 : 1);

        _isProviderAvailable = true;
        await SetOrderStatusAsync(invoice.Id, OrderStatus.Processing);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "commit"]);
        IsFlagged(await LoadAsync(invoice.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task OnHoldAfterTheAnswerWasLost_TheSaleIsSettled()
    {
        var invoice = await SeedAsync();
        _provider.FailuresLeft = 1;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await SetOrderStatusAsync(invoice.Id, OrderStatus.OnHold);

        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        // The provider may have it since before the hold
        _provider.Calls.ShouldBe(["commit", "commit"]);
        var settled = await LoadAsync(invoice.Id);
        settled.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.OpenRequest);
        IsFlagged(settled).ShouldBeFalse();
    }

    [Fact]
    public async Task SiteStoppedAfterThePayment_TheSaleIsStillRecorded_AndOnlyOnce()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        var invoice = await SeedPaidAsync(DateTime.UtcNow.AddHours(-1));

        await RunPaymentCheckAsync();
        await RunPaymentCheckAsync();

        _provider.Calls.ShouldBe(["commit"]);
        (await LoadAsync(invoice.Id)).ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc);
    }

    [Fact]
    public async Task SalesFromBeforeThisVersion_AreNeverSent()
    {
        await SeedPaidAsync(DateTime.UtcNow.AddHours(-1));

        await RunPaymentCheckAsync(); // the first run only stores the moment
        await RunPaymentCheckAsync();

        _provider.Calls.ShouldBeEmpty();
        CheckedUntil().ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task PaymentThatWasJustMade_IsLeftToItsOwnServer()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        await SeedPaidAsync(DateTime.UtcNow.AddMinutes(-5));

        await RunPaymentCheckAsync();

        _provider.Calls.ShouldBeEmpty();
        CheckedUntil().ShouldBeLessThan(DateTime.UtcNow.AddMinutes(-10), "so the next run looks at it");
    }

    [Fact]
    public async Task ManyMissedPayments_AreSpreadOverRuns()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-3));
        for (var i = 0; i < MissedTaxPaymentCheck.MaxAskedPerRun + 3; i++)
        {
            await SeedPaidAsync(DateTime.UtcNow.AddHours(-2).AddSeconds(i));
        }

        await RunPaymentCheckAsync();
        _provider.Calls.Count.ShouldBe(MissedTaxPaymentCheck.MaxAskedPerRun);
        await RunPaymentCheckAsync();
        _provider.Calls.Count.ShouldBe(MissedTaxPaymentCheck.MaxAskedPerRun + 3);
    }

    /// <summary>The shop does not let its provider record sales, and switches that on later.</summary>
    [Fact]
    public async Task ProviderDidNotWantTheSale_IsNotAskedAgain()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        var invoice = await SeedPaidAsync(DateTime.UtcNow.AddHours(-1));
        _provider.IsNotApplicable = true;
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        _provider.IsNotApplicable = false;

        await RunPaymentCheckAsync();

        _provider.Calls.ShouldBe(["commit"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderCannotBeUsedAtThePayment_StaffAreTold_AndItIsSentWhenThatIsSolved(bool areSettingsUnreadable)
    {
        var invoice = await SeedAsync();
        (_isProviderAvailable, _areSettingsUnreadable) = (areSettingsUnreadable, areSettingsUnreadable);
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBeEmpty();
        var waiting = await LoadAsync(invoice.Id);
        TaxTransactionRetrySchedule.IsPending(waiting.ExtendedData).ShouldBeTrue();
        IsFlagged(waiting).ShouldBeTrue();
        waiting.Notes!.Count(n => n.Description!.Contains("could not be used") && !n.VisibleToCustomer).ShouldBe(1);

        (_isProviderAvailable, _areSettingsUnreadable) = (true, false);
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit"]);
        var recorded = await LoadAsync(invoice.Id);
        TaxTransactionRetrySchedule.IsPending(recorded.ExtendedData).ShouldBeFalse();
        IsFlagged(recorded).ShouldBeFalse();
    }

    [Fact]
    public async Task ProviderCannotBeUsedAtARefund_TheRefundIsSentWhenThatIsSolved()
    {
        var invoice = await SeedAsync();
        var payment = invoice.Payments!.Single();
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        _isProviderAvailable = false;
        var refund = await AddRefundAsync(invoice.Id, 22m);
        await CreateHandler().HandleAsync(new PaymentRefundedNotification(payment, refund), CancellationToken.None);
        _isProviderAvailable = true;
        await MakeDueAsync(invoice.Id);
        await RunJobAsync();

        _provider.Calls.ShouldBe(["commit", "refund 22"]);
    }

    /// <summary>It would wait for a provider that never records anything.</summary>
    [Fact]
    public async Task ProviderThatOnlyCalculates_LeavesNoMark()
    {
        var invoice = await SeedAsync();
        await ChangeAsync(invoice.Id, data => data[Constants.ExtendedDataKeys.TaxProviderAlias] = new TestTaxProvider().Metadata.Alias);

        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);

        var paid = await LoadAsync(invoice.Id);
        TaxTransactionRetrySchedule.IsPending(paid.ExtendedData).ShouldBeFalse();
        IsFlagged(paid).ShouldBeFalse();
    }

    [Fact]
    public async Task MissedPayments_AreSentInTheScopeOfTheirOwnStore()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStore.EnsureDefaultStoreExistsAsync();
        var second = (await multiStore.CreateStoreAsync(new CreateStoreParameters { StoreKey = "second", DisplayName = "Second" })).ResultObject!;
        var first = (await multiStore.GetDefaultStoreAsync())!;
        SetCheckedUntil(DateTime.UtcNow.AddHours(-3));
        await SeedPaidAsync(DateTime.UtcNow.AddHours(-2), first.Id);
        await SeedPaidAsync(DateTime.UtcNow.AddHours(-1), second.Id);
        await using var services = CreateServices()
            .AddSingleton(_fixture.GetService<IStoreContext>())
            .AddSingleton(multiStore)
            .BuildServiceProvider();
        _activeStores.Clear();

        await RunPaymentCheckAsync(services);

        _provider.Calls.ShouldBe(["commit", "commit"]);
        _activeStores.Distinct().ShouldBe([first.Id, second.Id]);
    }

    /// <summary>A customer pays an invoice of a month ago.</summary>
    [Fact]
    public async Task MissedPaymentOfAnOlderInvoice_IsFoundByTheDailyCheck()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        var invoice = await SeedPaidAsync(DateTime.UtcNow.AddHours(-1), createdUtc: DateTime.UtcNow.AddDays(-30));

        await RunPaymentCheckAsync();
        _provider.Calls.ShouldBeEmpty();
        await RunPaymentCheckAsync(range: MissedTaxPaymentCheck.AllInvoices);

        _provider.Calls.ShouldBe(["commit"]);
        (await LoadAsync(invoice.Id)).ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc);
    }

    /// <summary>The old shop has reported this sale. Nobody published a payment for it, so the live handler never sends it.</summary>
    [Theory]
    [InlineData("imported", 0)]
    [InlineData("stripe", 1)]
    public async Task ImportedOrder_EditedByStaffAfterTheImport_IsNotReported(string paymentAlias, int expected)
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        var invoice = await SeedPaidAsync(DateTime.UtcNow.AddHours(-1), createdUtc: DateTime.UtcNow.AddDays(-30));
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id)).PaymentProviderAlias = paymentAlias;
            if (expected == 0)
            {
                (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).Source = new InvoiceSource { Type = Constants.InvoiceSources.Import };
            }

            await db.SaveChangesAsync();
        }

        await RunPaymentCheckAsync(range: MissedTaxPaymentCheck.AllInvoices);

        _provider.Calls.Count.ShouldBe(expected);
    }

    /// <summary>Nothing is due for a deposit, so it does not take one of the places of a run.</summary>
    [Theory]
    [InlineData(40)]
    [InlineData(150)]
    public async Task MissedPayment_IsFound_AlsoWhenTheShopTakesManyDeposits(int depositsPerDay)
    {
        const int days = 14;
        var start = DateTime.UtcNow.AddDays(-days - 1);
        SetCheckedUntil(start);
        var builder = _fixture.CreateDataBuilder();
        for (var i = 0; i < days * depositsPerDay; i++)
        {
            CreatePaid(builder, 50m, start.AddDays((double)i / depositsPerDay));
        }

        CreatePaid(builder, 110m, start.AddDays(4.6));
        await builder.SaveChangesAsync();

        for (var day = 1; day <= days; day++)
        {
            _fixture.DbContext.ChangeTracker.Clear();
            await CreateJob(_services).CheckPaymentsAsync(MissedTaxPaymentCheck.AllInvoices, start.AddDays(day), CancellationToken.None);
        }

        _provider.Calls.ShouldBe(["commit"]);
    }

    /// <summary>Nothing was missed: such a provider is never told about a payment.</summary>
    [Fact]
    public async Task ProviderThatOnlyCalculates_LogsNoWarningForEveryPayment()
    {
        SetCheckedUntil(DateTime.UtcNow.AddHours(-2));
        var invoice = await SeedPaidAsync(DateTime.UtcNow.AddHours(-1));
        await ChangeAsync(invoice.Id, data => data[Constants.ExtendedDataKeys.TaxProviderAlias] = new TestTaxProvider().Metadata.Alias);
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        var lines = new ConcurrentQueue<string>();
        foreach (var range in new[] { MissedTaxPaymentCheck.NewInvoices, MissedTaxPaymentCheck.AllInvoices })
        {
            await new TaxTransactionRetryJob(
                _services.GetRequiredService<IServiceScopeFactory>(),
                Mock.Of<ISeedDataInstallationState>(),
                Mock.Of<IRuntimeState>(),
                new RecordingWarningLogger<TaxTransactionRetryJob>(lines)).CheckPaymentsAsync(range, DateTime.UtcNow, CancellationToken.None);
        }

        lines.ShouldBeEmpty();
    }

    [Fact]
    public async Task BacklogThatIsMonthsOld_IsWorkedOff_AlsoWhenManyPaymentsHaveTheSameTime()
    {
        var captured = DateTime.UtcNow.AddDays(-100);
        SetCheckedUntil(captured.AddDays(-1));
        var builder = _fixture.CreateDataBuilder();
        for (var i = 0; i < 400; i++)
        {
            CreatePaid(builder, 50m, captured);
        }

        const int missed = MissedTaxPaymentCheck.MaxAskedPerRun + 3;
        for (var i = 0; i < missed; i++)
        {
            CreatePaid(builder, 110m, captured);
        }

        CreatePaid(builder, 110m, captured.AddSeconds(1));
        await builder.SaveChangesAsync();

        (await CheckAsync()).ShouldBeFalse("one payment is left");
        _provider.Calls.Count.ShouldBe(missed);
        (await CheckAsync()).ShouldBeTrue();
        _provider.Calls.Count.ShouldBe(missed + 1);

        Task<bool> CheckAsync()
        {
            _fixture.DbContext.ChangeTracker.Clear();
            return CreateJob(_services).CheckPaymentsAsync(MissedTaxPaymentCheck.AllInvoices, DateTime.UtcNow, CancellationToken.None);
        }
    }

    private void SetCheckedUntil(DateTime value)
    {
        foreach (var range in new[] { MissedTaxPaymentCheck.NewInvoices, MissedTaxPaymentCheck.AllInvoices })
        {
            _keyValues[range.CheckedUntilKey] = value.ToString("O", CultureInfo.InvariantCulture);
        }
    }

    private DateTime CheckedUntil() =>
        DateTime.Parse(_keyValues[MissedTaxPaymentCheck.NewInvoices.CheckedUntilKey]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private Task RunPaymentCheckAsync(IServiceProvider? services = null, MissedTaxPaymentCheck.InvoiceRange? range = null)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return CreateJob(services ?? _services).CheckPaymentsAsync(
            range ?? MissedTaxPaymentCheck.NewInvoices,
            DateTime.UtcNow,
            CancellationToken.None);
    }

    private void CreatePaid(TestDataBuilder builder, decimal paid, DateTime capturedUtc)
    {
        var invoice = builder.CreateInvoice(total: 110m);
        (invoice.SubTotal, invoice.AdjustedSubTotal, invoice.Tax, invoice.CurrencyCode) = (100m, 100m, 10m, "USD");
        invoice.DateCreated = capturedUtc.AddDays(-10);
        invoice.ShippingAddress.CountryCode = "US";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = _provider.Metadata.Alias;
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "calculation-1";
        builder.CreateOrder(invoice, status: OrderStatus.Processing);
        var payment = builder.CreatePayment(invoice, paid, "USD");
        (payment.DateCreated, payment.DateCapturedUtc) = (capturedUtc, capturedUtc);
    }

    private async Task<Invoice> SeedPaidAsync(DateTime capturedUtc, Guid? storeId = null, DateTime? createdUtc = null)
    {
        var invoice = await SeedAsync();
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.SingleAsync(p => p.InvoiceId == invoice.Id)).DateCapturedUtc = capturedUtc;
        var saved = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        (saved.StoreId, saved.DateCreated) = (storeId, createdUtc ?? saved.DateCreated);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    [Fact]
    public async Task ChangedWhileOnHold_IsSentOnRelease()
    {
        var invoice = await SeedAsync();
        var handler = CreateHandler();
        await handler.HandleAsync(new PaymentCreatedNotification(invoice.Payments!.Single()), CancellationToken.None);
        await SetOrderStatusAsync(invoice.Id, OrderStatus.OnHold);
        await LowerTo66Async(invoice.Id);
        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
            CancellationToken.None);
        _provider.Calls.ShouldBe(["commit"]);

        await SetOrderStatusAsync(invoice.Id, OrderStatus.Processing);
        var release = new OrderStatusChangedNotification(invoice.Orders!.Single(), OrderStatus.OnHold, OrderStatus.Processing);
        await handler.HandleAsync(release, CancellationToken.None);
        await handler.HandleAsync(release, CancellationToken.None);

        _provider.Calls.ShouldBe(["commit", "void", "commit"]);
    }

    private async Task CancelAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.SingleAsync(i => i.Id == invoiceId)).IsCancelled = true;
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetOrderStatusAsync(Guid invoiceId, OrderStatus status)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Orders.SingleAsync(o => o.InvoiceId == invoiceId)).Status = status;
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task LowerTo66Async(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        (invoice.SubTotal, invoice.AdjustedSubTotal, invoice.Tax, invoice.Total) = (60m, 60m, 6m, 66m);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Runs <see cref="_whileTheRetryRuns"/> before the first load after the second call to the provider, as another
    /// request can between two steps of the job.
    /// </summary>
    private IInvoiceService CreateInvoiceService(IInvoiceService inner)
    {
        var service = new Mock<IInvoiceService>();
        service
            .Setup(x => x.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, CancellationToken ct) =>
            {
                if (_whileTheRetryRuns is { } change && _provider.Calls.Count >= 2)
                {
                    _whileTheRetryRuns = null;
                    await change();
                }

                return await inner.GetInvoiceAsync(id, ct);
            });
        return service.Object;
    }

    private TaxTransactionLifecycleHandler CreateHandler() =>
        ActivatorUtilities.CreateInstance<TaxTransactionLifecycleHandler>(_services);

    /// <summary>Looking for marks reads every invoice, so a shop without a tax provider does that once a day.</summary>
    [Fact]
    public async Task ShopWithoutATaxProvider_IsLookedAtOnceADay()
    {
        var job = CreateJob(_services);
        var start = DateTime.UtcNow;
        await job.RetryDueInvoicesAsync(start, CancellationToken.None);
        await SeedDueAsync();

        await job.RetryDueInvoicesAsync(start.AddHours(23), CancellationToken.None);
        _provider.Calls.ShouldBeEmpty();

        await job.RetryDueInvoicesAsync(start.AddHours(24), CancellationToken.None);
        _provider.Calls.ShouldBe(["commit"]);
    }

    /// <summary>For example the refund of a sale at a provider that the shop has removed since.</summary>
    [Fact]
    public async Task SomethingIsWaiting_IsSentWhenDue_AlsoWithoutATaxProvider()
    {
        var invoice = await SeedDueAsync();
        await ChangeAsync(invoice.Id, data => TaxTransactionRetrySchedule.SetNext(data, DateTime.UtcNow.AddHours(3)));
        var job = CreateJob(_services);
        var start = DateTime.UtcNow;
        await job.RetryDueInvoicesAsync(start, CancellationToken.None);
        _provider.Calls.ShouldBeEmpty();

        await MakeDueAsync(invoice.Id);
        await job.RetryDueInvoicesAsync(start.AddMinutes(5), CancellationToken.None);
        _provider.Calls.ShouldBe(["commit"]);
    }

    [Theory]
    [InlineData("taxjar", null)]
    [InlineData("avalara", "7b0c5f0e-7a55-4a1d-9a07-0f6f3f0f2c11")]
    public async Task ShopWithATaxProvider_NewInvoicesAreFoundEveryRun_OldOnesWithinAnHour(string providerKey, string? storeId)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Add(new TaxProviderSetting
            {
                ProviderKey = providerKey,
                IsEnabled = true,
                StoreId = storeId == null ? null : Guid.Parse(storeId)
            });
            await db.SaveChangesAsync();
        }

        var job = CreateJob(_services);
        var start = DateTime.UtcNow;
        await job.RetryDueInvoicesAsync(start, CancellationToken.None);
        await SeedDueAsync();
        var old = await SeedDueAsync(age: 200);

        await job.RetryDueInvoicesAsync(start.AddMinutes(5), CancellationToken.None);
        _provider.Calls.ShouldBe(["commit"]);
        TaxTransactionRetrySchedule.IsPending((await LoadAsync(old.Id)).ExtendedData).ShouldBeTrue();

        await job.RetryDueInvoicesAsync(start.AddHours(1), CancellationToken.None);
        _provider.Calls.ShouldBe(["commit", "commit"]);
    }

    [Fact]
    public async Task ManyOldInvoicesAreDue_TheNextRunGoesOn()
    {
        for (var i = 0; i < 52; i++)
        {
            await SeedDueAsync(age: 200);
        }

        var job = CreateJob(_services);
        await job.RetryDueInvoicesAsync(DateTime.UtcNow, CancellationToken.None);
        _provider.Calls.Count.ShouldBe(50);
        await job.RetryDueInvoicesAsync(DateTime.UtcNow.AddMinutes(5), CancellationToken.None);
        _provider.Calls.Count.ShouldBe(52);
    }

    private async Task<Invoice> SeedDueAsync(int age = 0)
    {
        var invoice = await SeedAsync();
        await ChangeAsync(invoice.Id, data => TaxTransactionRetrySchedule.SetNext(data, DateTime.UtcNow.AddMinutes(-1)));
        await _fixture.DbContext.Invoices
            .Where(i => i.Id == invoice.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.DateCreated, DateTime.UtcNow.AddDays(-age)));
        return invoice;
    }

    private Task RunJobAsync()
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return CreateJob(_services).RetryDueInvoicesAsync(CancellationToken.None);
    }

    private static TaxTransactionRetryJob CreateJob(IServiceProvider services) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<IRuntimeState>(),
            NullLogger<TaxTransactionRetryJob>.Instance);

    private async Task<Invoice> SeedAsync(OrderStatus orderStatus = OrderStatus.Processing, decimal paid = 110m)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 110m);
        invoice.SubTotal = 100m;
        invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 10m;
        invoice.CurrencyCode = "USD";
        invoice.ShippingAddress.CountryCode = "US";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = _provider.Metadata.Alias;
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "calculation-1";
        builder.CreateOrder(invoice, status: orderStatus);
        var payment = builder.CreatePayment(invoice, paid, "USD");
        payment.DateCreated = DateTime.UtcNow.AddHours(-1);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task<Payment> AddRefundAsync(Guid invoiceId, decimal amount)
    {
        var refund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            Amount = -amount,
            CurrencyCode = "USD",
            PaymentSuccess = true,
            PaymentType = PaymentType.PartialRefund,
            DateCreated = DateTime.UtcNow
        };
        await using var db = _fixture.CreateDbContext();
        db.Payments.Add(refund);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return refund;
    }

    private Task MakeDueAsync(Guid invoiceId) =>
        ChangeAsync(invoiceId, data =>
        {
            if (data.ContainsKey(TaxLifecycleExtendedDataKeys.RetryAtUtc))
            {
                data[TaxLifecycleExtendedDataKeys.RetryAtUtc] = DateTime.UtcNow.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture);
            }
        });

    private async Task ChangeAsync(Guid invoiceId, Action<Dictionary<string, object>> change)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        var data = new Dictionary<string, object>(invoice.ExtendedData);
        change(data);
        invoice.ExtendedData = data;
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
    }

    private static bool IsFlagged(Invoice invoice) =>
        invoice.ExtendedData.ContainsKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired);

    private sealed class RecordingProvider : TaxProviderBase, ITaxTransactionLifecycleProvider
    {
        public List<string> Calls { get; } = [];
        public int FailuresLeft { get; set; }
        public string? FailOn { get; set; }
        public bool IsRefusal { get; set; }
        public bool IsNotApplicable { get; set; }
        public List<decimal> SaleTotals { get; } = [];

        /// <summary>Runs once, before the first answer without a failure.</summary>
        public Func<Task>? WhileAnswering { get; set; }

        public override TaxProviderMetadata Metadata => new(
            Alias: "recording",
            DisplayName: "Recording",
            Icon: "icon-cloud",
            Description: "Records what it is sent",
            SupportsRealTimeCalculation: true,
            RequiresApiCredentials: false);

        public override Task<TaxCalculationResult> CalculateOrderTaxAsync(
            TaxCalculationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(TaxCalculationResult.ZeroTax(request.LineItems));

        public Task<TaxTransactionLifecycleResult> CommitTransactionAsync(
            TaxTransactionCommitRequest request,
            CancellationToken cancellationToken = default)
        {
            SaleTotals.Add(request.SubTotal + request.ShippingAmount + request.TotalTax);
            return AnswerAsync("commit", $"recorded-{request.TransactionId}");
        }

        public Task<TaxTransactionLifecycleResult> VoidTransactionAsync(
            TaxTransactionVoidRequest request,
            CancellationToken cancellationToken = default)
            => AnswerAsync("void", request.TransactionId);

        public Task<TaxTransactionLifecycleResult> RefundTransactionAsync(
            TaxTransactionRefundRequest request,
            CancellationToken cancellationToken = default)
            => AnswerAsync(FormattableString.Invariant($"refund {request.RefundAmount:0.##}"), request.RefundReference);

        private async Task<TaxTransactionLifecycleResult> AnswerAsync(string call, string? transactionId)
        {
            Calls.Add(call);
            if (FailuresLeft > 0 && (FailOn == null || call == FailOn))
            {
                FailuresLeft--;
                return IsRefusal
                    ? TaxTransactionLifecycleResult.Refused("Not valid")
                    : TaxTransactionLifecycleResult.Failed("Timeout");
            }

            if (IsNotApplicable)
            {
                return TaxTransactionLifecycleResult.NotApplicable();
            }

            if (WhileAnswering is { } change)
            {
                WhileAnswering = null;
                await change();
            }

            return TaxTransactionLifecycleResult.Succeeded(transactionId);
        }
    }
}
