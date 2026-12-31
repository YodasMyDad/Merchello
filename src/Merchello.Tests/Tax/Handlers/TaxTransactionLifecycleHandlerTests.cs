using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.Checkout;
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
    public async Task PaymentCreated_StoreSettingsUnavailable_SendsNoTaxUntilTheyCanBeRead()
    {
        var invoice = await SeedInvoiceAsync("stripe-tax", "taxcalc_live_001", total: 110m, tax: 10m);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).PricesIncludeTax = true;
            await db.SaveChangesAsync();
        }

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_recorded_001");
        var isUnavailable = true;
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => isUnavailable
                ? throw new StoreSettingsUnavailableException("default", new TimeoutException())
                : new MerchelloStoreRuntimeSettings());
        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(x =>
                x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()) == Task.FromResult(InvoicePaymentStatus.Paid)),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance,
            storeSettingsService: storeSettings.Object);
        var notification = new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment
        });

        await handler.HandleAsync(notification, CancellationToken.None);
        lifecycleProvider.CommitRequests.ShouldBeEmpty();

        isUnavailable = false;
        await handler.HandleAsync(notification, CancellationToken.None);
        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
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

    [Fact]
    public async Task InvoiceCancelled_WhenFullyRefunded_SkipsVoidAndMarksVoidedWithoutDoubleCredit()
    {
        var invoice = await SeedInvoiceAsync(
            "avalara",
            initialTxId: "INV-FULL-REF",
            recordedTxId: "INV-FULL-REF",
            total: 110m,
            tax: 10m);

        var paidPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            CurrencyCode = "USD"
        };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Refund,
            CurrencyCode = "USD"
        };

        await using (var db = _fixture.CreateDbContext())
        {
            var persisted = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            var updatedExtendedData = new Dictionary<string, object>(persisted.ExtendedData)
            {
                [Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] =
                    System.Text.Json.JsonSerializer.Serialize(new[] { refundPayment.Id.ToString("N") })
            };
            persisted.ExtendedData = updatedExtendedData;
            db.Payments.AddRange(paidPayment, refundPayment);
            await db.SaveChangesAsync();
        }

        var lifecycleProvider = new StubLifecycleTaxProvider("avalara");
        var realPaymentService = _fixture.GetService<IPaymentService>();

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            realPaymentService,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Cancelled after full refund", 1), CancellationToken.None);

        lifecycleProvider.VoidRequests.ShouldBeEmpty();
        lifecycleProvider.RefundRequests.ShouldBeEmpty();

        await using var verifyDb = _fixture.CreateDbContext();
        var reloaded = await verifyDb.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc).ShouldBeTrue();
    }

    [Fact]
    public async Task InvoiceCancelled_WhenPartiallyRefunded_SendsCancelRemainderRefundInsteadOfVoidIdempotently()
    {
        var invoice = await SeedInvoiceAsync(
            "stripe-tax",
            initialTxId: "taxcalc_partial_1",
            recordedTxId: "tax_txn_partial_1",
            total: 110m,
            tax: 10m);

        var paidPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            CurrencyCode = "USD"
        };
        var partialRefund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -55m,
            PaymentSuccess = true,
            PaymentType = PaymentType.PartialRefund,
            CurrencyCode = "USD"
        };

        await using (var db = _fixture.CreateDbContext())
        {
            var persisted = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            var updatedExtendedData = new Dictionary<string, object>(persisted.ExtendedData)
            {
                [Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] =
                    System.Text.Json.JsonSerializer.Serialize(new[] { partialRefund.Id.ToString("N") })
            };
            persisted.ExtendedData = updatedExtendedData;
            db.Payments.AddRange(paidPayment, partialRefund);
            await db.SaveChangesAsync();
        }

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax");
        var realPaymentService = _fixture.GetService<IPaymentService>();

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            realPaymentService,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Cancel remainder", 1), CancellationToken.None);
        // Replay to confirm full idempotency
        await handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Cancel remainder", 1), CancellationToken.None);

        lifecycleProvider.VoidRequests.ShouldBeEmpty();
        lifecycleProvider.RefundRequests.ShouldHaveSingleItem();
        var cancelRefund = lifecycleProvider.RefundRequests[0];
        cancelRefund.OriginalTransactionId.ShouldBe("tax_txn_partial_1");
        cancelRefund.RefundReference.ShouldBe($"{invoice.InvoiceNumber}-cancel-rem");
        cancelRefund.RefundAmount.ShouldBe(55m);
        cancelRefund.RefundTaxAmount.ShouldBe(5m);
        cancelRefund.IsFullRefund.ShouldBeFalse();
        cancelRefund.HasPriorRefunds.ShouldBeTrue();

        await using var verifyDb = _fixture.CreateDbContext();
        var reloaded = await verifyDb.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc).ShouldBeTrue();
        reloaded.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds]
            .UnwrapJsonElement()!.ToString()!.ShouldContain(invoice.Id.ToString("N"));
    }

    [Fact]
    public async Task PaymentCreated_WhenDefaultStoreInvoiceUnderSecondaryAmbientStore_ScopesToDefaultStore()
    {
        var invoice = await SeedInvoiceAsync("avalara", "INV-DEFAULT-STORE", total: 100m, tax: 8m, storeId: null);
        var lifecycleProvider = new StubLifecycleTaxProvider("avalara");

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var secondaryStoreId = Guid.NewGuid();
        var scopeDisposed = false;
        var storeContextMock = new Mock<IStoreContext>();
        storeContextMock.SetupGet(s => s.CurrentStoreId).Returns(secondaryStoreId);
        storeContextMock.SetupGet(s => s.IsDefaultStore).Returns(false);
        storeContextMock.SetupGet(s => s.IsAllStoresScope).Returns(false);
        storeContextMock
            .Setup(s => s.BeginScope(Guid.Empty, StoreContext.DefaultStoreKey, true))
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

        storeContextMock.Verify(s => s.BeginScope(Guid.Empty, StoreContext.DefaultStoreKey, true), Times.Once);
        scopeDisposed.ShouldBeTrue();
        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PaymentCreated_GrossPricingWithDiscountsFreeShippingGiftCardAndPaymentFee_ReconcilesTaxExclusiveCommit()
    {
        // UK Gross store (20% VAT):
        // Product £120 gross with -£24 order discount -> £96 gross (£80 net + £16 VAT)
        // Shipping £12 gross with -£6 FreeShipping -> £6 gross (£5 net + £1 VAT)
        // GiftCard £25 (non-taxable, excluded from provider)
        // PaymentFee £3 + £0.60 PaymentFeeTax (excluded from provider)
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("London WH", "GB");
        warehouse.Address.AddressOne = "10 Warehouse Rd";
        warehouse.Address.TownCity = "London";
        warehouse.Address.PostalCode = "EC1A 1BB";
        var customer = builder.CreateCustomer($"gross-{Guid.NewGuid():N}@example.com", "Gross", "Buyer");
        var invoice = builder.CreateInvoice(customer.Email, 130.60m, customer);
        invoice.PricesIncludeTax = true;
        invoice.CurrencyCode = "GBP";
        invoice.SubTotal = 145.00m; // £120 product + £25 gift card
        invoice.Discount = 30.00m; // £24 order + £6 free shipping
        invoice.AdjustedSubTotal = 121.00m; // £96 product + £25 gift card
        invoice.PaymentFee = 3.00m;
        invoice.Tax = 17.60m; // £16 product + £1 shipping + £0.60 payment fee tax
        invoice.Total = 130.60m;
        invoice.ShippingAddress = new Address
        {
            AddressOne = "10 Downing St",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        };
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "taxjar";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = invoice.InvoiceNumber;
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.TaxJarExemptionType] = "wholesale";

        var order = builder.CreateOrder(invoice, warehouse, shippingOption: null, OrderStatus.ReadyToFulfill);
        order.ShippingCost = 12.00m;
        order.LineItems =
        [
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "UK-WIDGET",
                Name = "UK Widget",
                Quantity = 1,
                Amount = 120.00m,
                IsTaxable = true,
                TaxRate = 20m,
                LineItemType = LineItemType.Product
            },
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "DISC-ORDER",
                Name = "Order Discount",
                Quantity = 1,
                Amount = -24.00m,
                IsTaxable = false,
                LineItemType = LineItemType.Discount,
                ExtendedData = new Dictionary<string, object>
                {
                    [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                    [Constants.ExtendedDataKeys.DiscountValue] = 24.00m
                }
            },
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "DISC-SHIP",
                Name = "Half Off Shipping",
                Quantity = 1,
                Amount = -6.00m,
                IsTaxable = false,
                LineItemType = LineItemType.Discount,
                ExtendedData = new Dictionary<string, object>
                {
                    [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping)
                }
            },
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "GIFT-25",
                Name = "Gift Card",
                Quantity = 1,
                Amount = 25.00m,
                IsTaxable = false,
                LineItemType = LineItemType.GiftCard
            },
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "PAYFEE-CARD",
                Name = "Card Surcharge",
                Quantity = 1,
                Amount = 3.00m,
                IsTaxable = true,
                TaxRate = 20m,
                LineItemType = LineItemType.PaymentFee
            }
        ];

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lifecycleProvider = new StubLifecycleTaxProvider("taxjar");
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    PricesIncludeTax = true,
                    ShippingPricesIncludeTax = true
                }
            });

        var warehouseServiceMock = new Mock<IWarehouseService>();
        warehouseServiceMock
            .Setup(w => w.GetWarehouseByIdAsync(warehouse.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(warehouse);

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            paymentServiceMock.Object,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance,
            storeContext: null,
            storeSettingsService: storeSettingsMock.Object,
            warehouseService: warehouseServiceMock.Object);

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                Amount = 130.60m,
                PaymentSuccess = true,
                PaymentType = PaymentType.Payment
            }),
            CancellationToken.None);

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
        var commit = lifecycleProvider.CommitRequests[0];
        commit.SubTotal.ShouldBe(80.00m);
        commit.ShippingAmount.ShouldBe(5.00m);
        commit.TotalTax.ShouldBe(17.00m); // £16 product + £1 shipping (payment fee tax £0.60 excluded)
        commit.OriginAddress.ShouldNotBeNull();
        commit.OriginAddress!.PostalCode.ShouldBe("EC1A 1BB");
        commit.ExtendedData.ShouldNotBeNull();
        commit.ExtendedData![TaxLifecycleExtendedDataKeys.TaxJarExemptionType].ShouldBe("wholesale");

        commit.LineItems.ShouldHaveSingleItem();
        commit.LineItems[0].UnitPrice.ShouldBe(100.00m);
        commit.LineItems[0].Discount.ShouldBe(20.00m);
        commit.LineItems[0].TaxAmount.ShouldBe(16.00m);
    }

    [Fact]
    public async Task PaymentRefunded_WhenInvoiceIncludesGiftCardAndPaymentFee_CapsPartialRefundToProviderCoveredTotal()
    {
        // Product $100 + $10 tax = $110 provider-covered; GiftCard $50 + PaymentFee $5 = $165 total.
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US WH", "US");
        warehouse.Address.PostalCode = "94111";
        var customer = builder.CreateCustomer($"cap-{Guid.NewGuid():N}@example.com", "Cap", "Tester");
        var invoice = builder.CreateInvoice(customer.Email, 165m, customer);
        invoice.CurrencyCode = "USD";
        invoice.SubTotal = 150m;
        invoice.AdjustedSubTotal = 150m;
        invoice.PaymentFee = 5m;
        invoice.Tax = 10m;
        invoice.Total = 165m;
        invoice.ShippingAddress = new Address { CountryCode = "US", PostalCode = "90001" };
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "stripe-tax";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = "tax_txn_cap_1";

        var order = builder.CreateOrder(invoice, warehouse, shippingOption: null, OrderStatus.ReadyToFulfill);
        order.ShippingCost = 0m;
        order.LineItems =
        [
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "PROD-100",
                Name = "Product",
                Quantity = 1,
                Amount = 100m,
                IsTaxable = true,
                TaxRate = 10m,
                LineItemType = LineItemType.Product
            },
            new LineItem
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                Sku = "GC-50",
                Name = "Gift Card",
                Quantity = 1,
                Amount = 50m,
                IsTaxable = false,
                LineItemType = LineItemType.GiftCard
            }
        ];

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax");
        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        var originalPayment = new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = 165m, PaymentSuccess = true };
        var refundPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -120m,
            PaymentSuccess = true,
            PaymentType = PaymentType.PartialRefund
        };

        await handler.HandleAsync(new PaymentRefundedNotification(originalPayment, refundPayment), CancellationToken.None);

        lifecycleProvider.RefundRequests.ShouldHaveSingleItem();
        var req = lifecycleProvider.RefundRequests[0];
        req.ProviderCoveredTotal.ShouldBe(110m);
        req.RefundAmount.ShouldBe(110m);
        req.IsFullRefund.ShouldBeTrue();
        req.RefundTaxAmount.ShouldBe(10m);
        req.OriginAddress.ShouldNotBeNull();
        req.OriginAddress!.PostalCode.ShouldBe("94111");
    }

    [Fact]
    public async Task PaymentCreated_WhenCallerTokenCancelledAfterProviderCommit_StillPersistsMetadata()
    {
        var invoice = await SeedInvoiceAsync("stripe-tax", "taxcalc_ct_1", total: 110m, tax: 10m);
        using var cts = new CancellationTokenSource();
        var lifecycleProvider = new StubLifecycleTaxProvider(
            "stripe-tax",
            recordedTxId: "tax_txn_ct_1",
            onCommit: () => cts.Cancel());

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

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                Amount = 110m,
                PaymentSuccess = true,
                PaymentType = PaymentType.Payment
            }),
            cts.Token);

        await using var db = _fixture.CreateDbContext();
        var reloaded = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        reloaded.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc).ShouldBeTrue();
        reloaded.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId]
            .UnwrapJsonElement()!.ToString().ShouldBe("tax_txn_ct_1");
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

    [Fact]
    public async Task XB_03_GrossPricingTaxExemptZeroDestination_StripsHomeVatWithoutPhantomDiscount()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "US", TaxPercentage = 0m });
        var warehouse = dataBuilder.CreateWarehouse("UK Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Export Freight", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("us-exempt@example.com");
        customer.TaxExempt = true;
        var invoice = dataBuilder.CreateInvoice(
            customerEmail: customer.Email,
            total: 83.33m,
            customer: customer);
        invoice.CurrencyCode = "GBP";
        invoice.PricesIncludeTax = true;
        invoice.SubTotal = 100.00m;
        invoice.AdjustedSubTotal = 83.33m;
        invoice.Tax = 0m;
        invoice.Total = 83.33m;
        invoice.ShippingAddress = new Address
        {
            AddressOne = "100 Main St",
            TownCity = "New York",
            PostalCode = "10001",
            CountryCode = "US",
            CountyState = new CountyState { RegionCode = "NY" }
        };
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "avalara";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "tax_exempt_tx_01";
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;

        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        order.ShippingCost = 0m;
        var productRoot = dataBuilder.CreateProductRoot("Export Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Export Widget", productRoot, price: 100.00m);
        var lineItem = dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100.00m, taxRate: 0m);
        lineItem.IsTaxable = true;
        lineItem.TaxGroupId = taxGroup.Id;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lifecycleProvider = new StubLifecycleTaxProvider("avalara", recordedTxId: "avalara_exempt_01");
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    StoreCurrencyCode = "GBP",
                    PricesIncludeTax = true,
                    HomeTaxCountryCode = "GB",
                    DefaultShippingCountry = "GB"
                }
            });

        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            paymentServiceMock.Object,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance,
            storeContext: null,
            storeSettingsService: storeSettingsMock.Object,
            warehouseService: null,
            taxService: _fixture.GetService<ITaxService>());

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 83.33m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment
        };

        await handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
        var committed = lifecycleProvider.CommitRequests[0];
        committed.LineItems.ShouldHaveSingleItem();
        committed.LineItems[0].UnitPrice.ShouldBe(83.33m);
        committed.LineItems[0].Discount.ShouldBe(0m);
        committed.LineItems[0].TaxAmount.ShouldBe(0m);
    }

    [Fact]
    public async Task XB_03_PaymentCreated_WhenOrderIsOnHold_DefersCommitUntilHoldReleasedWithFinalTotals()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("US Tax 10%", 10m);
        var warehouse = dataBuilder.CreateWarehouse("US WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("hold-tax@example.com");
        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 110m, customer: customer);
        invoice.CurrencyCode = "USD";
        invoice.SubTotal = 100m;
        invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 10m;
        invoice.Total = 110m;
        invoice.ShippingAddress = new Address { AddressOne = "1 Main St", TownCity = "Austin", PostalCode = "78701", CountryCode = "US" };
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "stripe-tax";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_initial_01";

        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.OnHold);
        order.ShippingCost = 0m;
        var root = dataBuilder.CreateProductRoot("Base Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Base Widget", root, price: 100m);
        dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m, taxRate: 10m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_final_01");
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

        // 1. PaymentCreated while order is OnHold MUST defer commit.
        var initialPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 110m,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment
        };
        await handler.HandleAsync(new PaymentCreatedNotification(initialPayment), CancellationToken.None);
        lifecycleProvider.CommitRequests.ShouldBeEmpty();

        // 2. Post-purchase upsell updates invoice totals and releases order from OnHold -> ReadyToFulfill.
        await using (var updateDb = _fixture.CreateDbContext())
        {
            var persistedInvoice = await updateDb.Invoices
                .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
                .SingleAsync(i => i.Id == invoice.Id);
            var persistedOrder = persistedInvoice.Orders!.Single();
            persistedOrder.Status = OrderStatus.ReadyToFulfill;
            persistedInvoice.SubTotal = 150m;
            persistedInvoice.AdjustedSubTotal = 150m;
            persistedInvoice.Tax = 15m;
            persistedInvoice.Total = 165m;
            var ext = new Dictionary<string, object>(persistedInvoice.ExtendedData)
            {
                [Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_post_upsell_02",
                [TaxLifecycleExtendedDataKeys.ProviderTotalTax] = 15m,
                [TaxLifecycleExtendedDataKeys.ProviderCoveredTotal] = 165m
            };
            persistedInvoice.ExtendedData = ext;
            await updateDb.SaveChangesAsync();
        }

        // 3. Releasing OnHold commits the final post-upsell transaction ONCE (and replay is idempotent).
        order.Status = OrderStatus.ReadyToFulfill;
        await handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.OnHold, OrderStatus.ReadyToFulfill), CancellationToken.None);
        await handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.OnHold, OrderStatus.ReadyToFulfill), CancellationToken.None);

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
        lifecycleProvider.CommitRequests[0].TransactionId.ShouldBe("taxcalc_post_upsell_02");
        lifecycleProvider.CommitRequests[0].TotalTax.ShouldBe(15m);
    }

    [Fact]
    public async Task XB_03_InvoiceAggregateChanged_WhenCommittedInvoiceEdited_VoidsPriorAndRecommitsUpdatedTransaction()
    {
        var invoice = await SeedInvoiceAsync(
            "stripe-tax",
            initialTxId: "taxcalc_initial_edit",
            recordedTxId: "tax_recorded_orig",
            total: 110m,
            tax: 10m);

        await using (var updateDb = _fixture.CreateDbContext())
        {
            var persisted = await updateDb.Invoices.SingleAsync(i => i.Id == invoice.Id);
            persisted.SubTotal = 150m;
            persisted.AdjustedSubTotal = 150m;
            persisted.Tax = 15m;
            persisted.Total = 165m;
            var ext = new Dictionary<string, object>(persisted.ExtendedData)
            {
                [Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc] = DateTime.UtcNow.AddMinutes(-5).ToString("O"),
                [Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_amended_edit",
                [TaxLifecycleExtendedDataKeys.ProviderTotalTax] = 15m,
                [TaxLifecycleExtendedDataKeys.ProviderCoveredTotal] = 165m
            };
            persisted.ExtendedData = ext;
            await updateDb.SaveChangesAsync();
        }

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_recorded_amended");
        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        var reloaded = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(reloaded, AggregateChangeType.Updated, AggregateChangeSource.Invoice, reloaded),
            CancellationToken.None);

        // Idempotent replay with unchanged fingerprint should not void/commit again
        var reloadedAfter = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        await handler.HandleAsync(
            new InvoiceAggregateChangedNotification(reloadedAfter, AggregateChangeType.Updated, AggregateChangeSource.Invoice, reloadedAfter),
            CancellationToken.None);

        lifecycleProvider.VoidRequests.ShouldHaveSingleItem();
        lifecycleProvider.VoidRequests[0].TransactionId.ShouldBe("tax_recorded_orig");
        lifecycleProvider.VoidRequests[0].ReferenceSuffix.ShouldBe("rev-1");

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem();
        lifecycleProvider.CommitRequests[0].TransactionId.ShouldBe("taxcalc_amended_edit");
        lifecycleProvider.CommitRequests[0].TotalTax.ShouldBe(15m);
        lifecycleProvider.CommitRequests[0].ExtendedData.ShouldNotBeNull();
        lifecycleProvider.CommitRequests[0].ExtendedData![TaxLifecycleExtendedDataKeys.AmendmentSequence].ShouldBe("1");

        await using var verifyDb = _fixture.CreateDbContext();
        var verified = await verifyDb.Invoices.SingleAsync(i => i.Id == invoice.Id);
        verified.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId]
            .UnwrapJsonElement()!.ToString().ShouldBe("tax_recorded_amended");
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PaymentCreated_PricesWithAndWithoutTax_CommitsEveryLineWithoutTax(bool storePricesIncludeTax, bool listPricesIncludeTax)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            _fixture,
            "GBP",
            storePricesIncludeTax,
            listPricesIncludeTax,
            listPrice: listPricesIncludeTax ? 120m : 100m,
            storePrice: storePricesIncludeTax ? 105m : 100m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 2, 1));
        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            stored.ExtendedData = new Dictionary<string, object>(stored.ExtendedData)
            {
                [Constants.ExtendedDataKeys.TaxProviderAlias] = "stripe-tax",
                [Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_mixed"
            };
            await db.SaveChangesAsync();
        }

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_mixed");
        var payments = new Mock<IPaymentService>();
        payments
            .Setup(x => x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);
        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            payments.Object,
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = 345m, PaymentSuccess = true, PaymentType = PaymentType.Payment }),
            CancellationToken.None);

        var lines = lifecycleProvider.CommitRequests.ShouldHaveSingleItem().LineItems;
        lines.Select(li => (li.Sku, li.Quantity, li.UnitPrice, li.TaxAmount)).ShouldBe(
            [(store.ListProduct.Sku!, 2, 100m, 40m), (store.StoreProduct.Sku!, 1, 100m, 5m)],
            ignoreOrder: true);
    }

    [Fact]
    public async Task PaymentCreated_HomeRateOfZero_CommitsThePriceAndTheTaxAddedToIt()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No VAT at home", 0m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "HU", TaxPercentage = 27m });
        var invoice = builder.CreateInvoice(total: 127m);
        invoice.CurrencyCode = "GBP";
        invoice.PricesIncludeTax = true;
        invoice.SubTotal = 100m;
        invoice.AdjustedSubTotal = 127m;
        invoice.Tax = 27m;
        invoice.ShippingAddress.CountryCode = "HU";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "stripe-tax";
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_zero";
        var order = builder.CreateOrder(invoice);
        foreach (var amount in new[] { 60m, 40m })
        {
            builder.CreateLineItem(order, amount: amount, taxRate: 27m).TaxGroupId = taxGroup.Id;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lifecycleProvider = new StubLifecycleTaxProvider("stripe-tax", recordedTxId: "tax_zero");
        var handler = new TaxTransactionLifecycleHandler(
            _invoiceService,
            Mock.Of<IPaymentService>(x =>
                x.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>()) == Task.FromResult(InvoicePaymentStatus.Paid)),
            CreateProviderManagerMock(lifecycleProvider).Object,
            _scopeProvider,
            _currencyService,
            NullLogger<TaxTransactionLifecycleHandler>.Instance,
            storeSettingsService: Mock.Of<IMerchelloStoreSettingsService>(x =>
                x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new MerchelloStoreRuntimeSettings
                {
                    Merchello = new MerchelloSettings { StoreCurrencyCode = "GBP", PricesIncludeTax = true, EnableCrossBorderDynamicVat = true, HomeTaxCountryCode = "GB" }
                })),
            taxService: _fixture.GetService<ITaxService>());

        await handler.HandleAsync(
            new PaymentCreatedNotification(new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Amount = 127m, PaymentSuccess = true, PaymentType = PaymentType.Payment }),
            CancellationToken.None);

        lifecycleProvider.CommitRequests.ShouldHaveSingleItem().LineItems
            .Select(li => (li.UnitPrice, li.Discount, li.TaxAmount))
            .ShouldBe([(60m, 0m, 16.20m), (40m, 0m, 10.80m)], ignoreOrder: true);
    }

    private sealed class StubLifecycleTaxProvider(
        string alias,
        string? recordedTxId = null,
        bool throwOnCommit = false,
        Action? onCommit = null) : TaxProviderBase, ITaxTransactionLifecycleProvider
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
            onCommit?.Invoke();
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
