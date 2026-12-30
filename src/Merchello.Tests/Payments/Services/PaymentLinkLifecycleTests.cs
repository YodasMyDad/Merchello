using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Xunit;
using static Merchello.Tests.Payments.Services.PaymentLinkTestDriver;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A customer cannot pay with a link for an order that no longer takes a payment.
/// </summary>
[Collection("Integration Tests")]
public class PaymentLinkLifecycleTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly PaymentLinkTestDriver _driver;

    public PaymentLinkLifecycleTests(ServiceTestFixture fixture)
    {
        fixture.ResetDatabase();
        _fixture = fixture;
        _driver = new PaymentLinkTestDriver(fixture);
    }

    private PaymentLinkLifecycleHandler Handler =>
        ActivatorUtilities.CreateInstance<PaymentLinkLifecycleHandler>(_fixture.ServiceProvider, _driver.Links, _driver.Payments);

    [Fact]
    public async Task RefundOfTheDeposit_ClosesTheLinkForTheRest()
    {
        var (invoice, deposit) = await CreateHalfPaidWithLinkAsync();

        await Handler.HandleAsync(new PaymentRefundedNotification(deposit, await RefundAsync(deposit)), CancellationToken.None);

        _driver.Live.ShouldBeEmpty();
        _driver.CloseRequests.ShouldBe(["link_1"]);
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().StillLiveLinks.ShouldBeEmpty();

        await CancelAsync(invoice);
        _driver.CloseRequests.ShouldBe(["link_1"], "it is closed once");
    }

    /// <summary>As after an upgrade: the deposit was refunded by a version that left the link open.</summary>
    [Fact]
    public async Task CancellingARefundedOrder_ClosesItsLink()
    {
        var (invoice, deposit) = await CreateHalfPaidWithLinkAsync();
        await RefundAsync(deposit);

        await CancelAsync(invoice);

        _driver.Live.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALinkLeftOpenOnARefundedOrder_IsShownToStaff_WhoCanCloseIt()
    {
        var (invoice, deposit) = await CreateHalfPaidWithLinkAsync();
        await RefundAsync(deposit);

        var info = (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull();
        info.HasActiveLink.ShouldBeFalse();
        info.StillLiveLinks.ShouldHaveSingleItem().LinkId.ShouldBe("link_1");
        Ok(await _driver.Confirmations.ConfirmPaymentLinkClosedAsync(new ConfirmPaymentLinkClosedParameters
        {
            InvoiceId = invoice.Id, LinkId = "link_1", StaffName = "Alex"
        }));

        _driver.Live.ShouldBeEmpty();
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().StillLiveLinks.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALostDispute_ClosesTheLink()
    {
        var (invoice, deposit) = await CreateHalfPaidWithLinkAsync();
        var dispute = Ok(await _driver.Payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = Alias, DisputeId = "dp_1", OriginalTransactionId = deposit.TransactionId, InvoiceId = invoice.Id,
            IsResolved = true, Outcome = "lost", CurrencyCode = invoice.CurrencyCode, OccurredAtUtc = DateTime.UtcNow
        }));

        await Handler.HandleAsync(new PaymentDisputeResolvedNotification(dispute!, "dp_1", dispute!.DisputeStatus, deposit.Amount), CancellationToken.None);

        _driver.Live.ShouldBeEmpty();
    }

    [Fact]
    public async Task APartRefund_LeavesTheLink()
    {
        var (_, deposit) = await CreateHalfPaidWithLinkAsync();

        await Handler.HandleAsync(new PaymentRefundedNotification(deposit, await RefundAsync(deposit, 10m)), CancellationToken.None);

        _driver.Live.ShouldBe(["link_1"]);
    }

    /// <summary>Money that did not fit the order was given back, so the customer still has to pay.</summary>
    [Fact]
    public async Task RefundOfUnmatchedMoney_LeavesTheLink()
    {
        var (invoice, unmatched) = await _driver.RecordUnmatchedMoneyAsync();
        var refund = await RefundAsync(unmatched);
        Ok(await _driver.CreateLinkAsync(invoice));

        await Handler.HandleAsync(new PaymentRefundedNotification(unmatched, refund), CancellationToken.None);

        _driver.Live.ShouldBe(["link_1"]);
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().HasActiveLink.ShouldBeTrue();
    }

    /// <summary>These tests call the handler themselves; the shop needs a line for each notification.</summary>
    [Fact]
    public void EveryNotificationOfTheHandler_IsRegisteredAtStartup()
    {
        var handled = typeof(PaymentLinkLifecycleHandler).GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>))
            .Select(i => i.GetGenericArguments()[0].Name);
        var registered = Regex.Matches(
                StartupSourceReader.ReadAllRegistrationSources(),
                @"AddNotificationAsyncHandler<\s*(?:[\w.]+\.)?(\w+)\s*,\s*PaymentLinkLifecycleHandler\s*>")
            .Select(m => m.Groups[1].Value);

        registered.ShouldBe(handled, ignoreOrder: true);
    }

    private async Task<(Invoice Invoice, Payment Deposit)> CreateHalfPaidWithLinkAsync()
    {
        var invoice = await _driver.CreateInvoiceAsync(100m);
        var deposit = Ok(await _driver.RecordAsync(invoice, 40m, transactionId: "tx_deposit"));
        Ok(await _driver.CreateLinkAsync(invoice)).Amount.ShouldBe(60m);
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, deposit);
    }

    private async Task<Payment> RefundAsync(Payment payment, decimal? amount = null)
    {
        var refund = Ok(await _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id, Amount = amount ?? payment.Amount, Reason = "Not needed"
        }));
        _fixture.DbContext.ChangeTracker.Clear();
        return refund;
    }

    private async Task CancelAsync(Invoice invoice)
    {
        (await _fixture.GetService<IInvoiceService>().CancelInvoiceAsync(new() { InvoiceId = invoice.Id, Reason = "Not needed" })).Success.ShouldBeTrue();
        await Handler.HandleAsync(new InvoiceCancelledNotification(await _driver.ReadAsync(invoice), "Not needed", 1), CancellationToken.None);
    }
}
