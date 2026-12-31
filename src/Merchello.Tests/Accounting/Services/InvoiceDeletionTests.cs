using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using static Merchello.Tests.Payments.Services.PaymentLinkTestDriver;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// A deleted order cannot be paid, and never hides money.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceDeletionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly PaymentLinkTestDriver _driver;
    private readonly IInvoiceDeletionService _deletion;
    private readonly IInvoiceService _invoices;

    public InvoiceDeletionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        _driver = new PaymentLinkTestDriver(fixture);
        _invoices = fixture.GetService<IInvoiceService>();
        _deletion = (IInvoiceDeletionService)_invoices;
    }

    [Fact]
    public async Task DeletingAnOrder_ClosesItsPaymentLink()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));

        (await _invoices.SoftDeleteInvoicesAsync([invoice.Id])).ShouldBe(1);

        _driver.Live.ShouldBeEmpty();
        (await _driver.ReadAsync(invoice)).IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ALinkThatCannotBeClosed_KeepsTheOrder_UntilStaffConfirm()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.IsInstalled = false;

        (await RefusalAsync(invoice)).ShouldContain("payment link");

        Ok(await _driver.Confirmations.ConfirmPaymentLinkClosedAsync(new ConfirmPaymentLinkClosedParameters
        {
            InvoiceId = invoice.Id, LinkId = "link_1", StaffName = "Alex"
        }));
        await DeleteAsync(invoice);
    }

    [Fact]
    public async Task APaidOrder_IsKept_UntilItIsRefunded()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        var payment = Ok(await _driver.RecordAsync(invoice, 100m));

        (await RefusalAsync(invoice)).ShouldContain("Refund");
        _driver.IsInstalled = false;
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 40m, Reason = "Test order" }));
        (await RefusalAsync(invoice)).ShouldContain("Refund");
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 60m, Reason = "Test order" }));

        await DeleteAsync(invoice);
    }

    [Fact]
    public async Task AnAuthorizedOrder_IsKept_UntilItIsVoided_AlsoWithoutTheProvider()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        var payment = Ok(await _driver.RecordAsync(invoice, 100m, status: PaymentCaptureStatus.Authorized));

        (await RefusalAsync(invoice)).ShouldContain("Void");
        _driver.IsInstalled = false;
        Ok(await _driver.Payments.VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id, IsManualVoid = true }));

        await DeleteAsync(invoice);
    }

    [Fact]
    public async Task ABulkDelete_DeletesWhatItMay_AndNamesTheRest()
    {
        var unpaid = await _driver.CreateInvoiceAsync();
        var paid = await _driver.CreateInvoiceAsync();
        var linked = await _driver.CreateInvoiceAsync();
        Ok(await _driver.RecordAsync(paid, 100m));
        Ok(await _driver.CreateLinkAsync(linked));
        _driver.Unclosable.Add("link_1");

        var result = await _deletion.DeleteInvoicesAsync([paid.Id, unpaid.Id, linked.Id, Guid.NewGuid()]);

        result.DeletedCount.ShouldBe(1);
        result.Refused.Select(r => r.InvoiceNumber).ShouldBe([paid.InvoiceNumber, linked.InvoiceNumber], ignoreOrder: true);
        (await _driver.ReadAsync(unpaid)).IsDeleted.ShouldBeTrue();
        (await _driver.ReadAsync(paid)).IsDeleted.ShouldBeFalse();
        (await _driver.ReadAsync(linked)).IsDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task MoneyForADeletedOrder_BringsItBackAsCancelled()
    {
        var invoice = await _driver.CreateInvoiceAsync(orderStatus: OrderStatus.Pending);
        await DeleteAsync(invoice);

        var payment = Ok(await _driver.RecordAsync(invoice, 100m, webhookEventId: "evt_1"));

        var saved = await _driver.ReadAsync(invoice);
        saved.IsDeleted.ShouldBeFalse();
        saved.DateDeleted.ShouldBeNull();
        saved.IsCancelled.ShouldBeTrue();
        saved.Orders!.ShouldHaveSingleItem().Status.ShouldBe(OrderStatus.Cancelled);
        saved.Payments!.ShouldHaveSingleItem().Id.ShouldBe(payment.Id);
        saved.Notes.ShouldContain(n => n.Description!.Contains("was deleted") && n.Description.Contains("Refund it"));
    }

    /// <summary>Checkout gave up on the order before staff deleted it. Without the deletion it would be opened again.</summary>
    [Fact]
    public async Task MoneyForADeletedOrderThatHadExpired_BringsItBackAsCancelled()
    {
        var invoice = await _driver.CreateInvoiceAsync(orderStatus: OrderStatus.Pending);
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
            (tracked.IsCancelled, tracked.CancelledBy, tracked.CancellationReason) = (true, "System", "Expired unpaid checkout invoice");
            tracked.ExtendedData[Constants.ExtendedDataKeys.CancelledByExpirationJob] = true;
            tracked.Orders!.Single().Status = OrderStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        await DeleteAsync(invoice);

        Ok(await _driver.RecordAsync(invoice, 100m, webhookEventId: "evt_1"));

        var saved = await _driver.ReadAsync(invoice);
        saved.IsDeleted.ShouldBeFalse();
        saved.IsCancelled.ShouldBeTrue();
        saved.Orders!.ShouldHaveSingleItem().Status.ShouldBe(OrderStatus.Cancelled);
        saved.Payments!.ShouldHaveSingleItem().Amount.ShouldBe(100m);
        saved.Notes.ShouldContain(n => n.Description!.Contains("was deleted") && n.Description.Contains("Refund it"));
    }

    [Fact]
    public async Task TheSameWebhookAgain_DoesNotBringBackARefundedOrder()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        var payment = Ok(await _driver.RecordAsync(invoice, 100m, webhookEventId: "evt_1"));
        Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 100m, Reason = "Returned" }));
        await DeleteAsync(invoice);

        Ok(await _driver.RecordAsync(invoice, 100m, webhookEventId: "evt_1"));

        (await _driver.ReadAsync(invoice)).IsDeleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ADeletedOrder_CannotBePaid()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await DeleteAsync(invoice);

        (await _driver.PayAsync(invoice, PaymentResult.Completed("tx_9", 100m))).Success.ShouldBeFalse();
        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();
        (await _driver.RecordAsync(invoice, 100m, alias: "manual")).Success.ShouldBeFalse();
        (await _driver.ReadAsync(invoice)).Payments!.ShouldBeEmpty();
    }

    private async Task<string> RefusalAsync(Invoice invoice)
    {
        var result = await _deletion.DeleteInvoicesAsync([invoice.Id]);
        result.DeletedCount.ShouldBe(0);
        (await _driver.ReadAsync(invoice)).IsDeleted.ShouldBeFalse();
        return result.Refused.ShouldHaveSingleItem().Reason;
    }

    private async Task DeleteAsync(Invoice invoice)
    {
        var result = await _deletion.DeleteInvoicesAsync([invoice.Id]);
        result.DeletedCount.ShouldBe(1, string.Join(' ', result.Refused.Select(r => r.Reason)));
    }
}
