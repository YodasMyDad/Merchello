using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

[Collection("Integration Tests")]
public class ManualDisputeResolutionTests(SiteHandlersFixture fixture) : IClassFixture<SiteHandlersFixture>
{
    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_OpenToWon_ClearsDisputeRecordsNoteAndPublishesNotification()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var paymentService = fixture.GetService<IPaymentService>();
        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_quickpay_1");

        PaymentDisputeResolvedNotification? published = null;
        fixture.Handlers.On<PaymentDisputeResolvedNotification>(n =>
        {
            published = n;
            return Task.CompletedTask;
        });

        var res = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "won",
            Reason = "Won in Quickpay portal",
            ResolvedBy = "Lee"
        });

        res.Success.ShouldBeTrue(string.Join("; ", res.Messages.Select(m => m.Message)));
        res.ResultObject.ShouldNotBeNull();
        res.ResultObject!.IsDisputed.ShouldBeFalse();
        res.ResultObject.DisputeStatus.ShouldBe("won");

        published.ShouldNotBeNull();
        published!.DisputeId.ShouldBe("dp_quickpay_1");
        published.Outcome.ShouldBe("won");
        published.PreviousStatus.ShouldBe("open");

        await using var db = fixture.CreateDbContext();
        var updatedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        updatedInvoice.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("Won in Quickpay portal"));
    }

    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_OpenToLost_CreatesChargebackAndIsIdempotentWithLateWebhook()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var paymentService = fixture.GetService<IPaymentService>();
        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_partial_1", paymentAmount: 100m);

        var res = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "lost",
            Amount = 40m,
            Reason = "Partial chargeback lost",
            ResolvedBy = "Staff Member"
        });

        res.Success.ShouldBeTrue(string.Join("; ", res.Messages.Select(m => m.Message)));
        res.ResultObject!.IsDisputed.ShouldBeFalse();
        res.ResultObject.DisputeStatus.ShouldBe("lost");

        // A late webhook for the same disputeId must not create a second chargeback row
        var lateWebhook = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "quickpay",
            OriginalTransactionId = payment.TransactionId!,
            DisputeId = "dp_partial_1",
            IsResolved = true,
            Outcome = "lost",
            Amount = 40m,
            CurrencyCode = "USD",
            WebhookEventId = "late-evt-1"
        });
        lateWebhook.Success.ShouldBeTrue();

        await using var db = fixture.CreateDbContext();
        var chargebacks = await db.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback)
            .ToListAsync();
        chargebacks.Count.ShouldBe(1);
        chargebacks[0].Amount.ShouldBe(-40m);
        chargebacks[0].PaymentSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_LostToWon_ReversesActiveChargebackAndSetsPreviousStatusLost()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var paymentService = fixture.GetService<IPaymentService>();
        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_worldpay_1", paymentAmount: 85m);

        // First mark lost
        var lost = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "lost",
            Reason = "WorldPay chargeback",
            ResolvedBy = "Staff"
        });
        lost.Success.ShouldBeTrue();

        PaymentDisputeResolvedNotification? appealNotification = null;
        fixture.Handlers.On<PaymentDisputeResolvedNotification>(n =>
        {
            appealNotification = n;
            return Task.CompletedTask;
        });

        // Now reverse via manual Won (WorldPay appeal won)
        var won = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "won",
            Reason = "Appeal won in WorldPay",
            ResolvedBy = "Staff"
        });

        won.Success.ShouldBeTrue(string.Join("; ", won.Messages.Select(m => m.Message)));
        won.ResultObject!.DisputeStatus.ShouldBe("won");
        appealNotification.ShouldNotBeNull();
        appealNotification!.PreviousStatus.ShouldBe("lost");

        await using var db = fixture.CreateDbContext();
        var chargeback = await db.Payments.AsNoTracking()
            .SingleAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback);
        chargeback.PaymentSuccess.ShouldBeFalse();
        chargeback.DisputeStatus.ShouldBe("won");

        var status = await paymentService.GetInvoicePaymentStatusAsync(invoice.Id);
        status.ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_RejectsInvalidInputsAndNonDisputedPayment()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 50m);
        var cleanPayment = builder.CreatePayment(invoice, amount: 50m);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var paymentService = fixture.GetService<IPaymentService>();

        var invalidOutcome = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = cleanPayment.Id,
            Outcome = "maybe"
        });
        invalidOutcome.Success.ShouldBeFalse();

        var nonDisputed = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = cleanPayment.Id,
            Outcome = "won"
        });
        nonDisputed.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_LostWithReturnStoreCredit_KeepsStaffWarningNote()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_credit_1", paymentAmount: 100m);

        var giftCardService = fixture.GetService<IGiftCardService>();
        var cardRes = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            CardType = GiftCardType.StoreCredit,
            InitialBalance = 30m,
            CurrencyCode = "USD",
            IssuedToCustomerId = invoice.CustomerId,
            IsReloadable = true,
            PerformedBy = "Backoffice"
        });
        cardRes.Success.ShouldBeTrue();

        await using (var db = fixture.CreateDbContext())
        {
            var order = await db.Orders.FirstAsync(o => o.InvoiceId == invoice.Id);
            db.Returns.Add(new Return
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                OrderId = order.Id,
                CustomerId = invoice.CustomerId,
                RmaNumber = "RMA-DISP-1",
                Status = ReturnStatus.Completed,
                ReturnType = ReturnType.StoreCredit,
                GiftCardId = cardRes.ResultObject!.Id,
                RefundAmount = 30m,
                RefundAmountInStoreCurrency = 30m,
                CurrencyCode = "USD",
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var paymentService = fixture.GetService<IPaymentService>();
        var resolved = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "lost",
            Reason = "Lost dispute"
        });
        resolved.Success.ShouldBeTrue();

        await using (var db = fixture.CreateDbContext())
        {
            var updatedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            updatedInvoice.Notes.ShouldContain(n =>
                !n.VisibleToCustomer &&
                n.Description != null &&
                n.Description.Contains("store credit", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// The first dispute took 40 of the 100. Staff settle the second one, so the chargeback of the first stays as it is.
    /// </summary>
    [Theory]
    [InlineData(null, "won", null)]
    [InlineData(null, "lost", 60)]
    [InlineData("resolved_unknown", "won", null)]
    [InlineData("resolved_unknown", "lost", 60)]
    public async Task ResolvePaymentDisputeManuallyAsync_SecondDisputeOfAPayment_LeavesTheFirstOneAlone(
        string? webhookOutcome,
        string staffOutcome,
        int? expectedChargeback)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_first");
        await RecordDisputeAsync(payment, "dp_first", "lost", 40m);
        await RecordDisputeAsync(payment, "dp_second", null, 60m);
        if (webhookOutcome != null)
        {
            await RecordDisputeAsync(payment, "dp_second", webhookOutcome, 60m);
        }

        PaymentDisputeResolvedNotification? published = null;
        fixture.Handlers.On<PaymentDisputeResolvedNotification>(n =>
        {
            published = n;
            return Task.CompletedTask;
        });

        var resolved = await fixture.GetService<IPaymentService>().ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = staffOutcome,
            ResolvedBy = "Staff"
        });

        resolved.Success.ShouldBeTrue(string.Join("; ", resolved.Messages.Select(m => m.Message)));
        published.ShouldNotBeNull();
        published.DisputeId.ShouldBe("dp_second");
        published.ReversedChargeback.ShouldBeNull();

        await using var db = fixture.CreateDbContext();
        var chargebacks = await db.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback)
            .OrderBy(p => p.TransactionId)
            .Select(p => new { p.TransactionId, p.Amount, p.PaymentSuccess })
            .ToListAsync();
        chargebacks[0].ShouldBe(new { TransactionId = (string?)"CHB-dp_first", Amount = -40m, PaymentSuccess = true });
        chargebacks.Skip(1).ShouldBe(expectedChargeback is { } amount
            ? [new { TransactionId = (string?)"CHB-dp_second", Amount = (decimal)-amount, PaymentSuccess = true }]
            : []);

        var extendedData = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ExtendedData;
        DisputeHistory.Read(extendedData, payment.Id, "dp_first").IsLast("lost").ShouldBeTrue();
        DisputeHistory.Read(extendedData, payment.Id, "dp_second").IsLast(staffOutcome).ShouldBeTrue();
    }

    /// <summary>
    /// A later dispute that was won changes the status of the payment, but the first one still took its money. When the shop
    /// wins that one after all, staff can say so.
    /// </summary>
    [Fact]
    public async Task ResolvePaymentDisputeManuallyAsync_LostDisputeBeforeAWonOne_CanStillBeWon()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var (invoice, payment) = await SeedDisputedPaymentAsync("dp_first");
        await RecordDisputeAsync(payment, "dp_first", "lost", 40m);
        await RecordDisputeAsync(payment, "dp_second", null, 60m);
        await RecordDisputeAsync(payment, "dp_second", "won", 60m);
        PaymentDisputeResolvedNotification? published = null;
        fixture.Handlers.On<PaymentDisputeResolvedNotification>(n =>
        {
            published = n;
            return Task.CompletedTask;
        });

        var resolved = await fixture.GetService<IPaymentService>().ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "won",
            ResolvedBy = "Staff"
        });

        resolved.Success.ShouldBeTrue(string.Join("; ", resolved.Messages.Select(m => m.Message)));
        published.ShouldNotBeNull();
        (published.DisputeId, published.PreviousStatus, published.ReversedChargeback?.Amount).ShouldBe(("dp_first", "lost", -40m));
        await using var db = fixture.CreateDbContext();
        (await db.Payments.AnyAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Chargeback && p.PaymentSuccess)).ShouldBeFalse();
        var extendedData = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ExtendedData;
        DisputeHistory.Read(extendedData, payment.Id, "dp_first").IsLast("won").ShouldBeTrue();

        // Nothing is left to win
        (await fixture.GetService<IPaymentService>().ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = payment.Id,
            Outcome = "won",
            ResolvedBy = "Staff"
        })).Success.ShouldBeFalse();
    }

    private async Task RecordDisputeAsync(Payment payment, string disputeId, string? outcome, decimal amount)
    {
        (await fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "quickpay",
            OriginalTransactionId = payment.TransactionId!,
            DisputeId = disputeId,
            IsResolved = outcome != null,
            Outcome = outcome,
            Amount = amount,
            CurrencyCode = "USD",
            WebhookEventId = $"{disputeId}_{outcome ?? "open"}"
        })).Success.ShouldBeTrue();
    }

    private async Task<(Invoice Invoice, Payment Payment)> SeedDisputedPaymentAsync(string disputeId, decimal paymentAmount = 100m)
    {
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: $"{disputeId}@example.com");
        var warehouse = builder.CreateWarehouse("Main", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(customer: customer, total: paymentAmount);
        invoice.CurrencyCode = "USD";
        builder.CreateOrder(invoice, warehouse, shippingOption);
        var payment = builder.CreatePayment(invoice, amount: paymentAmount);
        payment.PaymentProviderAlias = "quickpay";
        payment.TransactionId = $"tx_{disputeId}";
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var opened = await fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "quickpay",
            OriginalTransactionId = payment.TransactionId!,
            DisputeId = disputeId,
            IsResolved = false,
            Amount = paymentAmount,
            CurrencyCode = "USD",
            Reason = "fraudulent",
            WebhookEventId = $"open_{disputeId}"
        });
        opened.Success.ShouldBeTrue();

        return (invoice, payment);
    }
}
