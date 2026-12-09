using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax.Handlers;

[Collection("Integration Tests")]
public class TaxTransactionLifecycleHandlerTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly ICurrencyService _currencyService;
    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;

    public TaxTransactionLifecycleHandlerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _invoiceService = fixture.GetService<IInvoiceService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _scopeProvider = fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
    }

    [Fact]
    public async Task PaymentCreated_WhenPaid_CommitsTransactionOnceAndPersistsRecordedTransactionId()
    {
        var invoice = await SeedInvoiceAsync("stripe-tax", "taxcalc_live_001", total: 110m, tax: 10m);
        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_recorded_001");

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var providerManagerMock = CreateProviderManagerMock(lifecycleProvider);

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            paymentServiceMock.Object,
            providerManagerMock.Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment
        };

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
        // Replay notification to verify idempotency guard
        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
        lifecycleProvider.CommitRequests[0].TransactionId.ShouldBe("taxcalc_live_001");
        lifecycleProvider.CommitRequests[0].InvoiceNumber.ShouldBe(invoice.InvoiceNumber);

        await using var db = _fixture.CreateDbContext();
        var reloaded = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloaded.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId]
            .UnwrapJsonElement()!.ToString().ShouldBe("tax_recorded_001");
        reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc).ShouldBeTrue();
    }

    [Fact]
    public async Task InvoiceCancelled_VoidsEffectiveTransactionIdIdempotently()
    {
        var invoice = await SeedInvoiceAsync(
            "avalara",
            initialTxId: "INV-AV-1",
            recordedTxId: "INV-AV-1",
            total: 108m,
            tax: 8m);
        var lifecycleProvider = new StubLifecycleTaxProvider("avalara");

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Customer requested", 1), CancellationToken.None);
        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Customer requested", 1), CancellationToken.None);

        lifecycleProvider.VoidRequests.ShouldHaveSingleItem();
        lifecycleProvider.VoidRequests[0].TransactionId.ShouldBe("INV-AV-1");

        await using var db = _fixture.CreateDbContext();
        var reloaded = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc).ShouldBeTrue();
    }

    [Fact]
    public async Task InvoiceCancelled_WhenNoProviderTransactionRecorded_SkipsVoidWithoutProviderCall()
    {
        var invoice = await SeedInvoiceAsync("taxjar", initialTxId: string.Empty, recordedTxId: null, total: 100m, tax: 8m);
        var lifecycleProvider = new StubLifecycleTaxProvider("taxjar");

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Abandoned unpaid order", 1), CancellationToken.None);

        lifecycleProvider.VoidRequests.ShouldBeEmpty();
    }

    [Fact]
    public async Task PaymentRefunded_RecordsProportionalRefundAndGuardsDuplicates()
    {
        var invoice = await SeedInvoiceAsync(
            "taxjar",
            initialTxId: "INV-TJ-1",
            recordedTxId: "INV-TJ-1",
            total: 110m,
            tax: 10m);
        var lifecycleProvider = new StubLifecycleTaxProvider("taxjar");

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        var originalPayment = new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = 110m, PaymentSuccess = true };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -55m,
            PaymentSuccess = true,
            PaymentType = PaymentType.PartialRefund,
            RefundReason = "Damaged item"
        };

        await handler.HandleAsync(new PaymentRefundedNotification(originalPayment, refundPayment), CancellationToken.None);
        await handler.HandleAsync(new PaymentRefundedNotification(originalPayment, refundPayment), CancellationToken.None);

        lifecycleProvider.RefundRequests.ShouldHaveSingleItem();
        var req = lifecycleProvider.RefundRequests[0];
        req.OriginalTransactionId.ShouldBe("INV-TJ-1");
        req.RefundAmount.ShouldBe(55m);
        req.RefundTaxAmount.ShouldBe(5m);
        req.IsFullRefund.ShouldBeFalse();
    }

    [Fact]
    public async Task PaymentCreated_WhenInvoiceBelongsToSecondaryStore_ScopesStoreContextBeforeResolvingProvider()
    {
        var secondaryStoreId = Guid.NewGuid();
        var invoice = await SeedInvoiceAsync("avalara", "INV-STORE2", total: 100m, tax: 8m, storeId: secondaryStoreId);
        var lifecycleProvider = new StubLifecycleTaxProvider("avalara");

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var scopeDisposed = false;
        var storeContextMock = new Mock<IStoreContext>();
        storeContextMock.SetupGet(s => s.CurrentStoreId).Returns(Guid.NewGuid());
        storeContextMock
            .Setup(s => s.BeginScope(secondaryStoreId, null, false))
            .Returns(new DisposableAction(() => scopeDisposed = true));

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            paymentServiceMock.Object,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance,
            storeContextMock.Object);

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                Amount = 100m,
                PaymentSuccess = true,
                PaymentType = PaymentType.Payment
            }),
            CancellationToken.None);

        storeContextMock.Verify(s => s.BeginScope(secondaryStoreId, null, false), Times.Once);
        scopeDisposed.ShouldBeTrue();
        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PaymentCreated_WhenProviderThrows_SwallowsExceptionWithoutBreakingPayment()
    {
        var invoice = await SeedInvoiceAsync("avalara", "INV-THROW", total: 100m, tax: 8m);
        var lifecycleProvider = new StubLifecycleTaxProvider("avalara", throwOnCommit: true);

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            paymentServiceMock.Object,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await Should.NotThrowAsync(async () =>
            await handler.HandleAsync(
                new PaymentCreatedNotification(new Payment
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = invoice.Id,
                    Amount = 100m,
                    PaymentSuccess = true,
                    PaymentType = PaymentType.Payment
                }),
                CancellationToken.None));
    }

    private async Task<Invoice> SeedInvoiceAsync(
        string providerAlias,
        string initialTxId,
        string? recordedTxId = null,
        decimal total = 110m,
        decimal tax = 10m,
        Guid? storeId = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer($"lifecycle-{Guid.NewGuid():N}@example.com", "Tax", "Tester");
        var invoice = builder.CreateInvoice(customer.Email, total, customer);
        invoice.StoreId = storeId;
        invoice.AdjustedSubTotal = total - tax;
        invoice.SubTotal = total - tax;
        invoice.Tax = tax;
        invoice.Total = total;
        invoice.CurrencyCode = "USD";
        invoice.ShippingAddress = new Address
        {
            AddressOne = "123 Main St",
            TownCity = "Los Angeles",
            PostalCode = "90001",
            CountryCode = "US",
            CountyState = new CountyState { RegionCode = "CA" }
        };
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = providerAlias;
        if (!string.IsNullOrWhiteSpace(initialTxId))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = initialTxId;
        }
        if (!string.IsNullOrWhiteSpace(recordedTxId))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = recordedTxId;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private static Mock<ITaxProviderManager> CreateProviderManagerMock(StubLifecycleTaxProvider provider)
    {
        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    provider,
                    new TaxProviderSetting { ProviderKey = provider.Metadata.Alias, IsEnabled = true },
                    configuration: null)
            ]);
        return managerMock;
    }

    private sealed class DisposableAction(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class StubLifecycleTaxProvider(
        string alias,
        string? recordedTxId = null,
        bool throwOnCommit = false) : TaxProviderBase, ITaxTransactionLifecycleProvider
    {
        public List<TaxTransactionCommitRequest> CommitRequests { get; } = [];
        public List<TaxTransactionVoidRequest> VoidRequests { get; } = [];
        public List<TaxTransactionRefundRequest> RefundRequests { get; } = [];

        public override TaxProviderMetadata Metadata => new(
            Alias: alias,
            DisplayName: alias,
            Icon: "icon-cloud",
            Description: "Stub lifecycle provider",
            SupportsRealTimeCalculation: true,
            RequiresApiCredentials: true);

        public override Task<TaxCalculationResult> CalculateOrderTaxAsync(
            TaxCalculationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(TaxCalculationResult.ZeroTax(request.LineItems));

        public Task<TaxTransactionLifecycleResult> CommitTransactionAsync(
            TaxTransactionCommitRequest request,
            CancellationToken cancellationToken = default)
        {
            CommitRequests.Add(request);
            if (throwOnCommit)
            {
                throw new InvalidOperationException("Simulated provider outage");
            }

            return Task.FromResult(TaxTransactionLifecycleResult.Succeeded(recordedTxId ?? request.TransactionId ?? request.InvoiceNumber));
        }

        public Task<TaxTransactionLifecycleResult> VoidTransactionAsync(
            TaxTransactionVoidRequest request,
            CancellationToken cancellationToken = default)
        {
            VoidRequests.Add(request);
            return Task.FromResult(TaxTransactionLifecycleResult.Succeeded(request.TransactionId));
        }

        public Task<TaxTransactionLifecycleResult> RefundTransactionAsync(
            TaxTransactionRefundRequest request,
            CancellationToken cancellationToken = default)
        {
            RefundRequests.Add(request);
            return Task.FromResult(TaxTransactionLifecycleResult.Succeeded(request.RefundReference));
        }
    }
}
