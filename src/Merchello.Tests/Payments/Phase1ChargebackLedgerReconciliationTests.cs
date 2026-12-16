using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class Phase1ChargebackLedgerReconciliationTests
{
    private readonly ServiceTestFixture _fixture;

    public Phase1ChargebackLedgerReconciliationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task RecordPaymentDisputeAsync_LostFullChargeback_CreatesDebitUpdatesStatusAndPreventsDoubleRefund()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.SubTotal = 100m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "pi_chargeback_full_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();

        // 1. Open dispute
        var opened = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_full_1",
            OriginalTransactionId = "pi_chargeback_full_1",
            InvoiceId = invoice.Id,
            IsResolved = false,
            Amount = 100m,
            CurrencyCode = "USD",
            Reason = "fraudulent",
            WebhookEventId = "evt_dp_open_1"
        });
        opened.Success.ShouldBeTrue();

        // 2. Resolve dispute as lost
        var lost = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_full_1",
            OriginalTransactionId = "pi_chargeback_full_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 100m,
            CurrencyCode = "USD",
            Reason = "fraudulent",
            WebhookEventId = "evt_dp_lost_1"
        });
        lost.Success.ShouldBeTrue();

        // 3. Verify chargeback debit record persisted
        _fixture.DbContext.ChangeTracker.Clear();
        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var chargeback = payments.Single(p => p.PaymentType == PaymentType.Chargeback);
        chargeback.Amount.ShouldBe(-100m);
        chargeback.ParentPaymentId.ShouldBe(payment.Id);
        chargeback.PaymentSuccess.ShouldBeTrue();
        chargeback.TransactionId.ShouldBe("CHB-dp_full_1");

        // 4. Verify centralized payment status is ChargedBack (NOT Paid!) and refundable amount is 0
        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });
        status.Status.ShouldBe(InvoicePaymentStatus.ChargedBack);
        status.StatusDisplay.ShouldBe("Charged Back");
        status.Status.GetPaymentStatusCssClass().ShouldBe("charged-back");
        status.TotalPaid.ShouldBe(100m);
        status.TotalRefunded.ShouldBe(0m);
        status.TotalChargedBack.ShouldBe(100m);
        status.NetPayment.ShouldBe(0m);
        status.BalanceDue.ShouldBe(100m);

        var parentWithChildren = payments.Single(p => p.Id == payment.Id);
        parentWithChildren.GetRefundableAmount().ShouldBe(0m);

        // 5. Verify replaying the lost dispute webhook is strictly idempotent
        var replay = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_full_1",
            OriginalTransactionId = "pi_chargeback_full_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 100m,
            CurrencyCode = "USD",
            Reason = "fraudulent",
            WebhookEventId = "evt_dp_lost_1_replay"
        });
        replay.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var chargebackCount = await _fixture.DbContext.Payments
            .AsNoTracking()
            .CountAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback);
        chargebackCount.ShouldBe(1);
    }

    [Fact]
    public async Task RecordPaymentDisputeAsync_WonDispute_LeavesInvoicePaidWithNoChargebackDebit()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 80m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 80m);
        payment.TransactionId = "pi_dispute_won_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();

        await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_won_1",
            OriginalTransactionId = "pi_dispute_won_1",
            InvoiceId = invoice.Id,
            IsResolved = false,
            Amount = 80m,
            Reason = "product_not_received"
        });

        var resolved = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_won_1",
            OriginalTransactionId = "pi_dispute_won_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "won",
            Amount = 80m
        });
        resolved.Success.ShouldBeTrue();

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.ShouldNotContain(p => p.PaymentType == PaymentType.Chargeback);

        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        status.Status.ShouldBe(InvoicePaymentStatus.Paid);
        status.TotalChargedBack.ShouldBe(0m);
        status.NetPayment.ShouldBe(80m);
    }

    [Fact]
    public async Task RecordPaymentDisputeAsync_LostPartialChargeback_ReducesNetPaymentAndMarksPartiallyPaid()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "pi_chargeback_partial_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var result = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_partial_1",
            OriginalTransactionId = "pi_chargeback_partial_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 40m,
            CurrencyCode = invoice.CurrencyCode
        });
        result.Success.ShouldBeTrue();

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        status.Status.ShouldBe(InvoicePaymentStatus.PartiallyPaid);
        status.TotalPaid.ShouldBe(100m);
        status.TotalChargedBack.ShouldBe(40m);
        status.NetPayment.ShouldBe(60m);
        status.BalanceDue.ShouldBe(40m);
        payments.Single(p => p.Id == payment.Id).GetRefundableAmount().ShouldBe(60m);
    }

    [Fact]
    public async Task LostChargeback_ExcludesFromPaidFilter_RevokesDigitalDownloads_AndCancelsPurchasedGiftCards()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "chargeback-buyer@example.com");
        var invoice = dataBuilder.CreateInvoice(customer: customer, total: 100m);
        invoice.SubTotal = 100m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = DateTime.UtcNow;
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "pi_downstream_chb_1";
        payment.PaymentProviderAlias = "stripe";

        var downloadLink = new DownloadLink
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            LineItemId = Guid.NewGuid(),
            CustomerId = customer.Id,
            MediaId = "media-1",
            FileName = "ebook.pdf",
            Token = "dl-token-chb-1",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.DownloadLinks.Add(downloadLink);

        var giftCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-CHB-TEST-0001",
            InitialBalance = 100m,
            CurrentBalance = 100m,
            CurrencyCode = "USD",
            Status = GiftCardStatus.Active,
            CardType = GiftCardType.Digital,
            SourceInvoiceId = invoice.Id,
            RecipientEmail = "recipient@example.com",
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.GiftCards.Add(giftCard);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var digitalProductService = _fixture.GetService<IDigitalProductService>();
        var reportingService = _fixture.GetService<IReportingService>();
        var giftCardService = _fixture.GetService<IGiftCardService>();

        // Before chargeback: invoice is in Paid filter and download link is active
        var paidBefore = await invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Paid
        });
        paidBefore.Items.ShouldContain(i => i.Id == invoice.Id);
        var linksBefore = await digitalProductService.GetInvoiceDownloadsAsync(invoice.Id);
        linksBefore.Count.ShouldBe(1);

        // Resolve dispute as lost
        var lost = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_downstream_1",
            OriginalTransactionId = "pi_downstream_chb_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        lost.Success.ShouldBeTrue();

        // Invoke clawback handler for the lost dispute notification
        var clawbackHandler = new GiftCardRefundClawbackHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            paymentService,
            giftCardService,
            NullLogger<GiftCardRefundClawbackHandler>.Instance);
        await clawbackHandler.HandleAsync(
            new PaymentDisputeResolvedNotification(lost.ResultObject!, "dp_downstream_1", "lost", 100m),
            CancellationToken.None);

        // After lost chargeback:
        // 1. Excluded from Paid filter
        var paidAfter = await invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Paid
        });
        paidAfter.Items.ShouldNotContain(i => i.Id == invoice.Id);

        // 2. Digital download links are revoked
        var linksAfter = await digitalProductService.GetInvoiceDownloadsAsync(invoice.Id);
        linksAfter.ShouldBeEmpty();

        // 3. Purchased gift card is cancelled
        _fixture.DbContext.ChangeTracker.Clear();
        var updatedGiftCard = await _fixture.DbContext.GiftCards.AsNoTracking().FirstAsync(g => g.Id == giftCard.Id);
        updatedGiftCard.Status.ShouldBe(GiftCardStatus.Cancelled);

        // 4. Sales breakdown deducts lost chargeback from net sales
        var breakdown = await reportingService.GetSalesBreakdownAsync(
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(1));
        breakdown.GrossSales.ShouldBe(100m);
        breakdown.Returns.ShouldBe(100m);
        breakdown.NetSales.ShouldBe(0m);
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyLostDisputeWithoutChargebackDebit_CalculatesStatusSafely()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 50m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 50m);
        payment.IsDisputed = false;
        payment.DisputeStatus = "lost";
        payment.DateDisputedUtc = DateTime.UtcNow.AddDays(-10);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();

        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        status.Status.ShouldBe(InvoicePaymentStatus.Paid);
        status.TotalChargedBack.ShouldBe(0m);
        status.NetPayment.ShouldBe(50m);
    }
}
