using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// What was saved about the payments of an order can't be read. Any of them may have been charged, so nothing else is
/// charged until staff have looked.
/// </summary>
[Collection("Integration Tests")]
public class UnreadablePaymentAttemptTests : IClassFixture<ServiceTestFixture>
{
    private const string Unreadable = "[{\"Key\":\"k1\",\"Provider[Redacted]as\":\"stripe\"}]";

    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;

    public UnreadablePaymentAttemptTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData("{\"Key\":\"k1\"}")]
    [InlineData("[null]")]
    [InlineData("[{\"Key\":")]
    [InlineData("[Redacted]")]
    public async Task NothingIsCharged(string stored)
    {
        var invoice = await OpenInvoiceAsync(stored);

        var first = await StartAsync(invoice.Id, "new");
        var second = await StartAsync(invoice.Id, "newer");
        var hold = await Holds.GetPaymentHoldAsync(_shopper.BasketId);

        hold.ShouldNotBeNull().CanPayAnotherWay.ShouldBeFalse();
        hold.MessageKey.ShouldBe("checkout.paymentNeedsCheck");
        first.Refusal.ShouldNotBeNull();
        second.Refusal.ShouldNotBeNull();
        (await Holds.ReleasePaymentHoldAsync(_shopper.BasketId)).ShouldNotBeNull("the customer can't decide this");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task NoAttempts_HoldNothing(string? stored)
    {
        var invoice = await OpenInvoiceAsync(stored, isSent: false);

        (await StartAsync(invoice.Id, "new")).Attempt.ShouldNotBeNull();
    }

    /// <summary>The bank already has the shopper's money: that is recorded, and the older payment still waits for staff.</summary>
    [Fact]
    public async Task ThePaymentTheShopperComesBackWith_IsNotRefused()
    {
        var invoice = await OpenInvoiceAsync(Unreadable);

        var claim = await StartAsync(invoice.Id, "new", isConfirmation: true);

        claim.Refusal.ShouldBeNull();
        var after = await LoadAsync(invoice.Id);
        PaymentAttempts.Find(after, "new").ShouldNotBeNull();
        PaymentAttempts.IsUnsettled(after).ShouldBeTrue("saving the new one must not lose the unreadable one");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaffSettleIt(bool wasPaid)
    {
        var invoice = await OpenInvoiceAsync(Unreadable);
        await StartAsync(invoice.Id, "new");

        if (wasPaid)
        {
            var recorded = await _shopper.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters
            {
                InvoiceId = invoice.Id, Amount = 40m, PaymentMethod = "Card"
            });
            recorded.Success.ShouldBeTrue(string.Join("; ", recorded.Messages.Select(x => x.Message)));
        }
        else
        {
            await _fixture.DbContext.Invoices.Where(i => i.Id == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.IsCancelled, true));
        }

        (await Holds.GetPaymentHoldAsync(_shopper.BasketId)).ShouldBeNull();
        PaymentAttempts.HasUnclear(await LoadAsync(invoice.Id)).ShouldBe(!wasPaid);
    }

    private ICheckoutInvoiceService Holds => (ICheckoutInvoiceService)_shopper.Invoices;

    private async Task<Invoice> OpenInvoiceAsync(string? stored, bool isSent = true)
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.ExtendedData.Remove(PaymentAttempts.Key);
        InFlightPayment.Clear(tracked);
        if (stored != null)
        {
            tracked.ExtendedData[PaymentAttempts.Key] = stored;
        }

        if (isSent)
        {
            // Every payment that is sent marks the invoice as well. After 15 minutes the shopper could pay another way.
            InFlightPayment.Mark(tracked, "stripe", null, DateTime.UtcNow.AddMinutes(-20));
        }

        await db.SaveChangesAsync();
        return await LoadAsync(invoice.Id);
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _shopper.LoadAsync(invoiceId);
    }

    private Task<PaymentAttemptClaim> StartAsync(Guid invoiceId, string key, bool isConfirmation = false) =>
        new PaymentAttemptLedger(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.PaymentProviderManagerMock.Object,
            NullLogger.Instance).StartAsync(
            new PaymentAttemptRequest
            {
                InvoiceId = invoiceId, ProviderAlias = "stripe", Key = key, IsClientKey = true, IsConfirmation = isConfirmation
            },
            CancellationToken.None);
}
