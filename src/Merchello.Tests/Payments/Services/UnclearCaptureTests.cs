using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Once a capture has no clear answer, only the gateway's word about that capture ends it, never an error on a retry.
/// </summary>
[Collection("Integration Tests")]
public class UnclearCaptureTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly SlowCaptureGateway _gateway = new();

    public UnclearCaptureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        CaptureTestDriver.Use(_fixture, _gateway);
    }

    /// <summary>
    /// The gateway is slow. The first capture of 40 times out, the retry with the same key is refused because the first one is
    /// still being processed, then the first one goes through. A third click must find it, not take 40 again.
    /// </summary>
    [Fact]
    public async Task ARefusedRetryOfAnUnclearCapture_DoesNotEndTheUnclearOne()
    {
        var (_, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        var first = await CaptureAsync(payment, 40m);
        first.Success.ShouldBeFalse();
        CaptureTestDriver.Text(first).ShouldContain("not known yet");

        var second = await CaptureAsync(payment, 40m);
        second.Success.ShouldBeFalse();

        _gateway.CompleteTheFirst();
        var third = await CaptureAsync(payment, 40m);

        _gateway.Taken.ShouldBe(40m, $"second: {CaptureTestDriver.Text(second)} | third: {CaptureTestDriver.Text(third)} | keys {string.Join(",", _gateway.Keys)}");
    }

    /// <summary>Staff think that the first one failed, and ask for another amount.</summary>
    [Fact]
    public async Task AnotherAmount_IsNotSentWhileTheUnclearOneCanStillBeProcessed()
    {
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await CaptureAsync(payment, 40m);
        await CaptureAsync(payment, 40m);
        await AgeAsync(invoice, payment, TimeSpan.FromMinutes(10));

        var other = await CaptureAsync(payment, 50m);
        _gateway.CompleteTheFirst();
        var last = await CaptureAsync(payment, 50m);

        CaptureTestDriver.Text(other).ShouldContain("not known yet");
        last.Success.ShouldBeTrue(CaptureTestDriver.Text(last));
        _gateway.Taken.ShouldBe(40m);
        (await ReadAsync(payment)).Amount.ShouldBe(40m);
    }

    /// <summary>Nothing is owed any more, so the gateway is only asked about the first capture.</summary>
    [Fact]
    public async Task ALookUpThatFindsNothingYet_DoesNotEndTheUnclearOne()
    {
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await CaptureAsync(payment, 40m);
        var paid = await _fixture.GetService<IPaymentService>().RecordManualPaymentAsync(
            new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 100m, PaymentMethod = "Bank" });
        paid.Success.ShouldBeTrue(CaptureTestDriver.Text(paid));

        var tooEarly = await CaptureAsync(payment, null);
        _gateway.CompleteTheFirst();
        var later = await CaptureAsync(payment, null);

        CaptureTestDriver.Text(tooEarly).ShouldContain("not known yet");
        later.Success.ShouldBeTrue(CaptureTestDriver.Text(later));
        (await ReadAsync(payment)).Amount.ShouldBe(40m, "money that the gateway took is recorded");
    }

    [Fact]
    public async Task ARefusedRetry_StillBlocksTheVoid()
    {
        var (_, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await CaptureAsync(payment, 40m);
        await CaptureAsync(payment, 40m);

        var voided = await _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });

        voided.Success.ShouldBeFalse();
        CaptureTestDriver.Text(voided).ShouldContain("may have gone through");
    }

    /// <summary>
    /// The server stopped while it was capturing. Only 15 minutes later does "nothing captured" prove that nothing will be.
    /// </summary>
    [Theory]
    [InlineData(225, "being captured now")]
    [InlineData(301, "Try again in 10 minutes")]
    [InlineData(901, null)]
    public async Task ASecondClickWhileTheFirstCanStillBeProcessed_SendsNothing(int seconds, string? refusal)
    {
        _gateway.IsSlow = false;
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            CaptureAttempts.Save(tracked, CaptureAttempts.Create(tracked, payment, null, 100m, false, DateTime.UtcNow.AddSeconds(-seconds)));
            await db.SaveChangesAsync();
        }

        var result = await CaptureAsync(payment, null);

        _gateway.Keys.Count.ShouldBe(refusal == null ? 1 : 0, CaptureTestDriver.Text(result));
        if (refusal != null)
        {
            CaptureTestDriver.Text(result).ShouldContain(refusal);
        }
    }

    private async Task AgeAsync(Invoice invoice, Payment payment, TimeSpan time)
    {
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        var open = CaptureAttempts.FindOpen(tracked, payment).ShouldNotBeNull();
        CaptureAttempts.Save(tracked, open with { SentUtc = open.SentUtc - time, StartedUtc = open.StartedUtc - time });
        await db.SaveChangesAsync();
    }

    private async Task<Payment> ReadAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
    }

    private Task<CrudResult<Payment>> CaptureAsync(Payment payment, decimal? amount) =>
        _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = amount });
}
