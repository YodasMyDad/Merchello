using System.Net.Http;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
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
    public async Task RecordPaymentDisputeAsync_LostPartialChargeback_ReducesNetPaymentAndMarksChargedBack()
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

        status.Status.ShouldBe(InvoicePaymentStatus.ChargedBack);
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
        invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 0m;
        invoice.TaxInStoreCurrency = 0m;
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

    [Fact]
    public async Task ChargedBackInvoice_RejectsProcessPaymentManualPaymentAndBatchMarkAsPaid()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "pi_block_repay_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var lost = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_block_repay_1",
            OriginalTransactionId = "pi_block_repay_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        lost.Success.ShouldBeTrue();

        // 1. ProcessPaymentAsync rejects ChargedBack invoice (P0-02)
        var processResult = await paymentService.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        processResult.Success.ShouldBeFalse();
        processResult.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("chargeback", StringComparison.OrdinalIgnoreCase));

        // 2. RecordManualPaymentAsync rejects ChargedBack invoice (P0-02)
        var manualResult = await paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = 100m,
            PaymentMethod = "bank_transfer",
            Reference = "MANUAL-RETRY"
        });
        manualResult.Success.ShouldBeFalse();

        // 3. BatchMarkAsPaidAsync refuses to post payments to ChargedBack invoice (P0-02)
        var batchResult = await paymentService.BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters
        {
            InvoiceIds = [invoice.Id],
            PaymentMethod = "bank_transfer",
            Reference = "BATCH-RETRY"
        });
        batchResult.Success.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var paymentCount = await _fixture.DbContext.Payments
            .AsNoTracking()
            .CountAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment);
        paymentCount.ShouldBe(1);
    }

    [Fact]
    public async Task RecordWebhookRefundAsync_CumulativeRefundAfterPartialChargeback_RecordsFullRefundDelta()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m, currencyCode: "USD");
        payment.TransactionId = "pi_cum_chb_1";
        payment.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();

        // 1. Partial chargeback of $40 leaves $60 refundable
        var chb = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_cum_chb_1",
            OriginalTransactionId = "pi_cum_chb_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 40m,
            CurrencyCode = "USD"
        });
        chb.Success.ShouldBeTrue();

        // 2. Cumulative Stripe charge.refunded webhook for $30 MUST NOT be dropped because 30 <= 40 chargeback (P0-04!)
        var refund1 = await paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_cum_1",
            OriginalTransactionId = "pi_cum_chb_1",
            InvoiceId = invoice.Id,
            Amount = 30m,
            CurrencyCode = "USD",
            IsCumulativeAmount = true,
            WebhookEventId = "evt_ref_cum_1"
        });
        refund1.Success.ShouldBeTrue();
        refund1.ResultObject.ShouldNotBeNull();
        refund1.ResultObject!.Amount.ShouldBe(-30m);

        // 3. Second cumulative refund webhook for $50 records incremental -$20 delta (leaving $10 net)
        var refund2 = await paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_cum_2",
            OriginalTransactionId = "pi_cum_chb_1",
            InvoiceId = invoice.Id,
            Amount = 50m,
            CurrencyCode = "USD",
            IsCumulativeAmount = true,
            WebhookEventId = "evt_ref_cum_2"
        });
        refund2.Success.ShouldBeTrue();
        refund2.ResultObject.ShouldNotBeNull();
        refund2.ResultObject!.Amount.ShouldBe(-20m);

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var parent = payments.Single(p => p.Id == payment.Id);
        parent.GetRefundedAmount().ShouldBe(50m);
        parent.GetChargedBackAmount().ShouldBe(40m);
        parent.GetRefundableAmount().ShouldBe(10m);
    }

    [Fact]
    public async Task DisputeOutcomeMapping_PayPalFailClosed_AndAppealReversalRecordsChargeback()
    {
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        var paypal = new PayPalPaymentProvider(httpFactoryMock.Object, null, NullLogger<PayPalPaymentProvider>.Instance);
        await paypal.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "test-client",
            ["clientSecret"] = "test-secret",
            ["webhookId"] = "WH-TEST"
        }));

        // 1. PayPal RESOLVED_WITH_PAYOUT must map to "won" (P1-03)
        var payoutPayload = """
            {
              "id": "WH-PAYOUT-1",
              "event_type": "CUSTOMER.DISPUTE.RESOLVED",
              "resource": {
                "dispute_id": "PP-D-PAYOUT-1",
                "disputed_transactions": [{ "seller_transaction_id": "CAP-1" }],
                "dispute_amount": { "value": "50.00", "currency_code": "USD" },
                "dispute_outcome": { "outcome_code": "RESOLVED_WITH_PAYOUT" }
              }
            }
            """;
        var payoutResult = await paypal.ProcessWebhookAsync(payoutPayload, new Dictionary<string, string>());
        payoutResult.Success.ShouldBeTrue();
        payoutResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        payoutResult.DisputeOutcome.ShouldBe("won");

        // 2. Unknown PayPal outcome code must fail closed to "resolved_unknown" (NEVER "lost"!) (P1-03)
        var unknownPayload = """
            {
              "id": "WH-UNKNOWN-1",
              "event_type": "CUSTOMER.DISPUTE.RESOLVED",
              "resource": {
                "dispute_id": "PP-D-UNKNOWN-1",
                "disputed_transactions": [{ "seller_transaction_id": "CAP-2" }],
                "dispute_amount": { "value": "50.00", "currency_code": "USD" },
                "dispute_outcome": { "outcome_code": "FUTURE_UNRECOGNIZED_OUTCOME" }
              }
            }
            """;
        var unknownResult = await paypal.ProcessWebhookAsync(unknownPayload, new Dictionary<string, string>());
        unknownResult.Success.ShouldBeTrue();
        unknownResult.DisputeOutcome.ShouldBe("resolved_unknown");

        // 3. PaymentService receiving "resolved_unknown" creates NO chargeback debit and logs an internal review note
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.TransactionId = "CAP-APPEAL-1";
        payment.PaymentProviderAlias = "paypal";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var unknownRecord = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "paypal",
            DisputeId = "PP-D-APPEAL-1",
            OriginalTransactionId = "CAP-APPEAL-1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "resolved_unknown",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        unknownRecord.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Payments.AsNoTracking()
            .CountAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback))
            .ShouldBe(0);
        var updatedInvoice = await _fixture.DbContext.Invoices.AsNoTracking().FirstAsync(i => i.Id == invoice.Id);
        updatedInvoice.Notes.ShouldContain(n =>
            n.Description != null &&
            n.Description.Contains("please review", StringComparison.OrdinalIgnoreCase));

        // 4. Appeal reversal: "won" -> later "lost" on same DisputeId MUST NOT be skipped and MUST post chargeback debit!
        var wonRecord = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "paypal",
            DisputeId = "PP-D-APPEAL-2",
            OriginalTransactionId = "CAP-APPEAL-1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "won",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        wonRecord.Success.ShouldBeTrue();

        var appealLost = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "paypal",
            DisputeId = "PP-D-APPEAL-2",
            OriginalTransactionId = "CAP-APPEAL-1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 100m,
            CurrencyCode = "USD"
        });
        appealLost.Success.ShouldBeTrue();

        // 5. Out-of-order delayed :opened event after :resolved:lost must NOT re-open dispute
        var lateOpen = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "paypal",
            DisputeId = "PP-D-APPEAL-2",
            OriginalTransactionId = "CAP-APPEAL-1",
            InvoiceId = invoice.Id,
            IsResolved = false,
            Amount = 100m,
            CurrencyCode = "USD"
        });
        lateOpen.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var paymentsAfterAppeal = await _fixture.DbContext.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id)
            .ToListAsync();
        paymentsAfterAppeal.Count(p => p.PaymentType == PaymentType.Chargeback).ShouldBe(1);
        var parentAfterAppeal = paymentsAfterAppeal.Single(p => p.Id == payment.Id);
        parentAfterAppeal.IsDisputed.ShouldBeFalse();
        parentAfterAppeal.DisputeStatus.ShouldBe("lost");
    }

    [Fact]
    public async Task MixedPartialChargebackAndRefund_ExcludedFromDunningStatementsAndFilters_AndMappedAccurately()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "account-chb@example.com", firstName: "Acct", lastName: "Buyer");
        customer.HasAccountTerms = true;
        customer.PaymentTermsDays = 30;

        var invoice = dataBuilder.CreateInvoice(customer: customer, total: 100m);
        invoice.SubTotal = 100m;
        invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 0m;
        invoice.TaxInStoreCurrency = 0m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = DateTime.UtcNow.AddDays(-20);
        invoice.DueDate = DateTime.UtcNow.AddDays(-10);

        var payment = dataBuilder.CreatePayment(invoice, amount: 100m, currencyCode: "USD");
        payment.TransactionId = "pi_mixed_status_1";
        payment.PaymentProviderAlias = "stripe";

        var partialRefund = dataBuilder.CreatePayment(invoice, amount: -10m, currencyCode: "USD");
        partialRefund.PaymentType = PaymentType.PartialRefund;
        partialRefund.ParentPaymentId = payment.Id;
        partialRefund.TransactionId = "re_mixed_status_1";
        partialRefund.PaymentProviderAlias = "stripe";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var statementService = new StatementService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            paymentService,
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IPdfService>(),
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "USD",
                Store = new StoreSettings { Name = "Test Store" }
            }));
        var reminderService = new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            paymentService,
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<InvoiceReminderService>.Instance);
        var paymentLinkService = _fixture.GetService<IPaymentLinkService>();

        // Record $40 lost partial chargeback -> total paid $100, refunded $10, charged back $40 -> ChargedBack (P1-04)
        var chb = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_mixed_status_1",
            OriginalTransactionId = "pi_mixed_status_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 40m,
            CurrencyCode = "USD"
        });
        chb.Success.ShouldBeTrue();

        // 1. Excluded from BOTH Paid and Unpaid invoice queries
        var paidQuery = await invoiceService.QueryInvoices(new InvoiceQueryParameters { PaymentStatusFilter = InvoicePaymentStatusFilter.Paid });
        paidQuery.Items.ShouldNotContain(i => i.Id == invoice.Id);
        var unpaidQuery = await invoiceService.QueryInvoices(new InvoiceQueryParameters { PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid });
        unpaidQuery.Items.ShouldNotContain(i => i.Id == invoice.Id);

        // 2. StatementService excludes from outstanding balance, paged outstanding list, and reconciles closing balance to 0
        var outstandingBalance = await statementService.GetOutstandingBalanceAsync(customer.Id);
        outstandingBalance.TotalOutstanding.ShouldBe(0m);
        outstandingBalance.InvoiceCount.ShouldBe(0);

        var outstandingPaged = await statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters());
        outstandingPaged.Items.ShouldNotContain(i => i.Id == invoice.Id);

        var statementData = await statementService.GetStatementDataAsync(new GenerateStatementParameters
        {
            CustomerId = customer.Id,
            PeriodStart = DateTime.UtcNow.AddDays(-30),
            PeriodEnd = DateTime.UtcNow.AddDays(1)
        });
        statementData.ClosingBalance.ShouldBe(0m);
        statementData.Lines.ShouldContain(t => t.Type == "Dispute Adjustment");

        // 3. InvoiceReminderService sends ZERO overdue reminders
        var reminderResult = await reminderService.ProcessRemindersAsync(new InvoiceReminderSettings
        {
            ReminderDaysBeforeDue = 7,
            OverdueReminderIntervalDays = 7,
            MaxOverdueReminders = 3
        });
        reminderResult.OverdueRemindersSent.ShouldBe(0);
        reminderResult.DueSoonRemindersSent.ShouldBe(0);

        // 4. PaymentLinkService reports IsChargedBack = true and blocks link generation
        var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoice.Id);
        linkInfo.ShouldNotBeNull();
        linkInfo!.IsChargedBack.ShouldBeTrue();
        linkInfo.IsPaid.ShouldBeFalse();
        linkInfo.HasActiveLink.ShouldBeFalse();

        // 5. OrdersDtoMapper maps ChargedBack status, IsOverdue=false, TotalChargedBack=40, TotalRefunded=10, and blank BalanceStatusLabel
        var loadedInvoice = await invoiceService.GetInvoiceAsync(invoice.Id);
        loadedInvoice.ShouldNotBeNull();
        var mapper = new OrdersDtoMapper(
            paymentService,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILocalityCatalog>(),
            _fixture.GetService<IFulfilmentService>(),
            _fixture.GetService<IWarehouseService>());
        var detailDto = await mapper.MapToDetailAsync(
            loadedInvoice!,
            new Dictionary<Guid, string>(),
            new Dictionary<Guid, string?>(),
            CancellationToken.None);
        detailDto.PaymentStatus.ShouldBe(InvoicePaymentStatus.ChargedBack);
        detailDto.IsOverdue.ShouldBeFalse();
        detailDto.TotalChargedBack.ShouldBe(40m);
        detailDto.TotalRefunded.ShouldBe(10m);
        detailDto.BalanceStatus.ShouldBe("Charged Back");
        detailDto.BalanceStatusLabel.ShouldBe("");
    }

    [Fact]
    public async Task StripeAndPayPalTestWebhooks_PropagateDisputeOutcomeAndOriginalTransactionId()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var stripe = new StripePaymentProvider(currencyService, NullLogger<StripePaymentProvider>.Instance);
        await stripe.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_12345",
            ["publishableKey"] = "pk_test_12345",
            ["webhookSecret"] = "whsec_test_12345"
        }));

        // Stripe default charge.dispute.closed -> lost + originalTransactionId (P2-06)
        var (stripeLostPayload, stripeLostHeaders) = await stripe.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "charge.dispute.closed",
            TransactionId = "pi_test_dispute_1",
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "USD"
        });
        stripeLostHeaders["X-Merchello-Skip-Validation"] = "true";
        var stripeLost = await stripe.ProcessWebhookAsync(stripeLostPayload, stripeLostHeaders);
        stripeLost.Success.ShouldBeTrue();
        stripeLost.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        stripeLost.DisputeOutcome.ShouldBe("lost");
        stripeLost.OriginalTransactionId.ShouldBe("pi_test_dispute_1");

        // Stripe explicit DisputeOutcome = "won"
        var (stripeWonPayload, stripeWonHeaders) = await stripe.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "charge.dispute.closed",
            TransactionId = "pi_test_dispute_2",
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "USD",
            DisputeOutcome = "won"
        });
        stripeWonHeaders["X-Merchello-Skip-Validation"] = "true";
        var stripeWon = await stripe.ProcessWebhookAsync(stripeWonPayload, stripeWonHeaders);
        stripeWon.Success.ShouldBeTrue();
        stripeWon.DisputeOutcome.ShouldBe("won");

        // PayPal explicit DisputeOutcome = "won" and "lost"
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        var paypal = new PayPalPaymentProvider(httpFactoryMock.Object, currencyService, NullLogger<PayPalPaymentProvider>.Instance);
        await paypal.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "test-client",
            ["clientSecret"] = "test-secret",
            ["webhookId"] = "WH-TEST"
        }));

        var (ppWonPayload, ppWonHeaders) = await paypal.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "CUSTOMER.DISPUTE.RESOLVED",
            TransactionId = "CAP-TEST-1",
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "USD",
            DisputeOutcome = "won"
        });
        ppWonHeaders["X-Merchello-Skip-Validation"] = "true";
        var ppWon = await paypal.ProcessWebhookAsync(ppWonPayload, ppWonHeaders);
        ppWon.Success.ShouldBeTrue();
        ppWon.DisputeOutcome.ShouldBe("won");
    }
}
