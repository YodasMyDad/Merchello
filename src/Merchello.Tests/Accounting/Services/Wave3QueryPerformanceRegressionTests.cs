using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Wave 3 regression tests for MEM-01 (InvoiceService.QueryInvoices SQL payment status filtering)
/// and MEM-02 (StatementService.GetOutstandingInvoicesPagedAsync SQL EXISTS + aggregate filtering).
/// </summary>
[Collection("Integration Tests")]
public class Wave3QueryPerformanceRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoiceService;
    private readonly IStatementService _statementService;
    private readonly IPaymentService _paymentService;

    public Wave3QueryPerformanceRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _statementService = new StatementService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _paymentService,
            fixture.GetService<ICurrencyService>(),
            Mock.Of<IPdfService>(),
            fixture.GetService<IOptions<MerchelloSettings>>());
    }

    [Fact]
    public async Task QueryInvoices_PaymentStatusFilter_MatchesCalculatePaymentStatusAcrossAllStatusesAndPages()
    {
        // Arrange - Create one invoice for each payment state + zero-total + failed-payment-only
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("filter@example.com", "Filter", "Tester");
        var baseTime = DateTime.UtcNow.AddDays(-10);

        // 1. Fully Paid (100 total, 100 paid)
        var paidInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        paidInvoice.InvoiceNumber = "INV-PAID";
        paidInvoice.DateCreated = baseTime.AddMinutes(1);
        AddPayment(dataBuilder, paidInvoice, amount: 100m, paymentSuccess: true);

        // 2. Unpaid (100 total, no payments)
        var unpaidInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        unpaidInvoice.InvoiceNumber = "INV-UNPAID";
        unpaidInvoice.DateCreated = baseTime.AddMinutes(2);

        // 3. Partially Paid (100 total, 40 paid)
        var partialInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        partialInvoice.InvoiceNumber = "INV-PARTIAL";
        partialInvoice.DateCreated = baseTime.AddMinutes(3);
        AddPayment(dataBuilder, partialInvoice, amount: 40m, paymentSuccess: true);

        // 4. Fully Refunded (100 total, 100 paid, -100 refunded) -> neither Paid nor Unpaid filter
        var refundedInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        refundedInvoice.InvoiceNumber = "INV-REFUNDED";
        refundedInvoice.DateCreated = baseTime.AddMinutes(4);
        var refundedPay = AddPayment(dataBuilder, refundedInvoice, amount: 100m, paymentSuccess: true);
        AddRefund(dataBuilder, refundedInvoice, refundedPay, amount: 100m, isPartial: false, reason: "Full refund");

        // 5. Partially Refunded (100 total, 100 paid, -25 refunded) -> matches Paid filter
        var partRefundedInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        partRefundedInvoice.InvoiceNumber = "INV-PARTREF";
        partRefundedInvoice.DateCreated = baseTime.AddMinutes(5);
        var partRefundedPay = AddPayment(dataBuilder, partRefundedInvoice, amount: 100m, paymentSuccess: true);
        AddRefund(dataBuilder, partRefundedInvoice, partRefundedPay, amount: 25m, isPartial: true, reason: "Partial refund");

        // 6. Zero-total invoice (0 total, no payments) -> Paid by CalculatePaymentStatus
        var zeroInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 0m, customer: customer);
        zeroInvoice.InvoiceNumber = "INV-ZERO";
        zeroInvoice.DateCreated = baseTime.AddMinutes(6);

        // 7. Failed payment only (100 total, failed 100 payment) -> Unpaid
        var failedPayInvoice = dataBuilder.CreateInvoice("filter@example.com", total: 100m, customer: customer);
        failedPayInvoice.InvoiceNumber = "INV-FAILEDPAY";
        failedPayInvoice.DateCreated = baseTime.AddMinutes(7);
        AddPayment(dataBuilder, failedPayInvoice, amount: 100m, paymentSuccess: false);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Paid filter (all on one page and across pages of size 2)
        var paidAll = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Paid,
            OrderBy = InvoiceOrderBy.DateAsc,
            CurrentPage = 1,
            AmountPerPage = 10
        });
        var paidPage1 = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Paid,
            OrderBy = InvoiceOrderBy.DateAsc,
            CurrentPage = 1,
            AmountPerPage = 2
        });
        var paidPage2 = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Paid,
            OrderBy = InvoiceOrderBy.DateAsc,
            CurrentPage = 2,
            AmountPerPage = 2
        });

        // Act - Unpaid filter
        var unpaidAll = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid,
            OrderBy = InvoiceOrderBy.DateAsc,
            CurrentPage = 1,
            AmountPerPage = 10
        });
        var unpaidPage2 = await _invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            PaymentStatusFilter = InvoicePaymentStatusFilter.Unpaid,
            OrderBy = InvoiceOrderBy.DateAsc,
            CurrentPage = 2,
            AmountPerPage = 2
        });

        // Assert - Exact parity with CalculatePaymentStatus
        paidAll.TotalItems.ShouldBe(3);
        paidAll.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-PAID", "INV-PARTREF", "INV-ZERO"]);
        paidPage1.TotalItems.ShouldBe(3);
        paidPage1.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-PAID", "INV-PARTREF"]);
        paidPage2.TotalItems.ShouldBe(3);
        paidPage2.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-ZERO"]);

        unpaidAll.TotalItems.ShouldBe(3);
        unpaidAll.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-UNPAID", "INV-PARTIAL", "INV-FAILEDPAY"]);
        unpaidPage2.TotalItems.ShouldBe(3);
        unpaidPage2.Items.Select(i => i.InvoiceNumber).ShouldBe(["INV-FAILEDPAY"]);

        foreach (var inv in paidAll.Items)
        {
            var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments ?? [],
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode
            });
            details.Status.ShouldBeOneOf(InvoicePaymentStatus.Paid, InvoicePaymentStatus.PartiallyRefunded);
        }

        foreach (var inv in unpaidAll.Items)
        {
            var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv.Payments ?? [],
                InvoiceTotal = inv.Total,
                CurrencyCode = inv.CurrencyCode
            });
            details.Status.ShouldBeOneOf(InvoicePaymentStatus.Unpaid, InvoicePaymentStatus.PartiallyPaid);
        }
    }

    [Fact]
    public async Task GetOutstandingInvoicesPagedAsync_AccountCustomersOnlyAndMixedStatuses_FiltersAndPagesAccurately()
    {
        // Arrange - Account customer vs non-account customer with mixed invoice states
        var dataBuilder = _fixture.CreateDataBuilder();
        var accountCustomer = dataBuilder.CreateCustomer("acct@example.com", "Account", "Corp");
        accountCustomer.HasAccountTerms = true;
        var retailCustomer = dataBuilder.CreateCustomer("retail@example.com", "Retail", "Buyer");
        retailCustomer.HasAccountTerms = false;

        var now = DateTime.UtcNow;

        // Account unpaid (overdue)
        var acctOverdue = dataBuilder.CreateInvoice("acct@example.com", total: 200m, customer: accountCustomer);
        acctOverdue.InvoiceNumber = "ACCT-01-OVERDUE";
        acctOverdue.DueDate = now.AddDays(-5);

        // Account partially paid (not overdue)
        var acctPartial = dataBuilder.CreateInvoice("acct@example.com", total: 150m, customer: accountCustomer);
        acctPartial.InvoiceNumber = "ACCT-02-PARTIAL";
        acctPartial.DueDate = now.AddDays(10);
        AddPayment(dataBuilder, acctPartial, amount: 50m, paymentSuccess: true);

        // Account partially paid then partially refunded (still owes 120 -> outstanding)
        var acctPartialRef = dataBuilder.CreateInvoice("acct@example.com", total: 150m, customer: accountCustomer);
        acctPartialRef.InvoiceNumber = "ACCT-03-PARTIAL-REF";
        acctPartialRef.DueDate = now.AddDays(20);
        var p3 = AddPayment(dataBuilder, acctPartialRef, amount: 50m, paymentSuccess: true);
        AddRefund(dataBuilder, acctPartialRef, p3, amount: 20m, isPartial: true, reason: "Adjustment");

        // Account paid in full (excluded)
        var acctPaid = dataBuilder.CreateInvoice("acct@example.com", total: 100m, customer: accountCustomer);
        acctPaid.InvoiceNumber = "ACCT-04-PAID";
        acctPaid.DueDate = now.AddDays(-2);
        AddPayment(dataBuilder, acctPaid, amount: 100m, paymentSuccess: true);

        // Account paid in full then partially refunded (settled -> excluded!)
        var acctPaidThenPartRef = dataBuilder.CreateInvoice("acct@example.com", total: 100m, customer: accountCustomer);
        acctPaidThenPartRef.InvoiceNumber = "ACCT-05-SETTLED-REF";
        acctPaidThenPartRef.DueDate = now.AddDays(-1);
        var p5 = AddPayment(dataBuilder, acctPaidThenPartRef, amount: 100m, paymentSuccess: true);
        AddRefund(dataBuilder, acctPaidThenPartRef, p5, amount: 30m, isPartial: true, reason: "Goodwill partial refund");

        // Account fully refunded (excluded)
        var acctRefunded = dataBuilder.CreateInvoice("acct@example.com", total: 100m, customer: accountCustomer);
        acctRefunded.InvoiceNumber = "ACCT-06-REFUNDED";
        var p6 = AddPayment(dataBuilder, acctRefunded, amount: 100m, paymentSuccess: true);
        AddRefund(dataBuilder, acctRefunded, p6, amount: 100m, isPartial: false, reason: "Full refund");

        // Non-account customer unpaid (excluded when AccountCustomersOnly = true)
        var retailUnpaid = dataBuilder.CreateInvoice("retail@example.com", total: 90m, customer: retailCustomer);
        retailUnpaid.InvoiceNumber = "RETAIL-01-UNPAID";
        retailUnpaid.DueDate = now.AddDays(-3);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - AccountCustomersOnly = true, paged (size 2)
        var page1 = await _statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
        {
            AccountCustomersOnly = true,
            SortBy = "duedate",
            SortDirection = "asc",
            Page = 1,
            PageSize = 2
        });
        var page2 = await _statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
        {
            AccountCustomersOnly = true,
            SortBy = "duedate",
            SortDirection = "asc",
            Page = 2,
            PageSize = 2
        });
        var overdueOnly = await _statementService.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
        {
            AccountCustomersOnly = true,
            OverdueOnly = true,
            Page = 1,
            PageSize = 10
        });

        // Assert
        page1.TotalItems.ShouldBe(3);
        page1.Items.Select(x => x.InvoiceNumber).ShouldBe(["ACCT-01-OVERDUE", "ACCT-02-PARTIAL"]);
        page2.TotalItems.ShouldBe(3);
        page2.Items.Select(x => x.InvoiceNumber).ShouldBe(["ACCT-03-PARTIAL-REF"]);

        overdueOnly.TotalItems.ShouldBe(1);
        overdueOnly.Items.Single().InvoiceNumber.ShouldBe("ACCT-01-OVERDUE");
        overdueOnly.Items.Single().IsOverdue.ShouldBeTrue();
    }

    private static Payment AddPayment(TestDataBuilder builder, Invoice invoice, decimal amount, bool paymentSuccess)
    {
        var payment = builder.CreatePayment(invoice, amount: amount, currencyCode: invoice.CurrencyCode);
        payment.PaymentType = PaymentType.Payment;
        payment.PaymentSuccess = paymentSuccess;
        return payment;
    }

    private static Payment AddRefund(
        TestDataBuilder builder,
        Invoice invoice,
        Payment parentPayment,
        decimal amount,
        bool isPartial,
        string reason)
    {
        var refund = builder.CreatePayment(invoice, amount: -Math.Abs(amount), currencyCode: invoice.CurrencyCode, description: reason);
        refund.PaymentType = isPartial ? PaymentType.PartialRefund : PaymentType.Refund;
        refund.ParentPaymentId = parentPayment.Id;
        refund.RefundReason = reason;
        refund.PaymentSuccess = true;
        return refund;
    }
}
