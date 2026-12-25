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
/// What was saved about the captures of an order can't be read. One of them may have taken money, so the gateway is asked
/// before anything is captured or voided.
/// </summary>
[Collection("Integration Tests")]
public class UnreadableCaptureTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly SlowCaptureGateway _gateway = new() { IsSlow = false };

    public UnreadableCaptureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        CaptureTestDriver.Use(_fixture, _gateway);
    }

    [Fact]
    public async Task MoneyThatWasCaptured_IsRecordedAndNotTakenAgain()
    {
        var (_, payment) = await AuthorizeAsync(changedAgo: TimeSpan.Zero);
        _gateway.TakeElsewhere(40m);

        var result = await CaptureAsync(payment, 40m);

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        _gateway.Keys.ShouldBeEmpty();
        _gateway.Taken.ShouldBe(40m);
        (await _fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).Amount.ShouldBe(40m);
    }

    [Fact]
    public async Task ACaptureThatCanStillBeProcessed_IsHeld()
    {
        var (_, payment) = await AuthorizeAsync(changedAgo: TimeSpan.Zero);

        var first = await CaptureAsync(payment, 40m);
        var second = await CaptureAsync(payment, 40m);
        var voided = await _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });

        first.Success.ShouldBeFalse();
        second.Success.ShouldBeFalse();
        voided.Success.ShouldBeFalse();
        _gateway.Keys.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheGatewayTookNothing_TheMoneyCanBeCapturedOrVoided(bool isVoided)
    {
        var (_, payment) = await AuthorizeAsync(changedAgo: TimeSpan.FromMinutes(16));

        if (isVoided)
        {
            var voided = await _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });
            voided.Success.ShouldBeTrue(CaptureTestDriver.Text(voided));
            return;
        }

        var result = await CaptureAsync(payment, 40m);

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        _gateway.Keys.ShouldHaveSingleItem().ShouldNotStartWith("unreadable");
        _gateway.Taken.ShouldBe(40m);
    }

    /// <summary>The unreadable capture can be of any payment, so what it may have taken is not taken from the others.</summary>
    [Fact]
    public void AnotherAuthorizedPayment_CountsAsBeingCaptured()
    {
        var first = new Payment { Id = Guid.NewGuid(), Amount = 60m, CaptureStatus = PaymentCaptureStatus.Authorized };
        var second = new Payment { Id = Guid.NewGuid(), Amount = 40m, CaptureStatus = PaymentCaptureStatus.Authorized };
        var invoice = new Invoice { Id = Guid.NewGuid(), Payments = [first, second], ExtendedData = new() { [CaptureAttempts.Key] = "[{\"Star[Redacted]Utc\":1}]" } };

        CaptureAttempts.GetAmountInFlight(invoice, first.Id).ShouldBe(40m);
        CaptureAttempts.CloseAsNothingTaken(invoice, CaptureAttempts.FindOpen(invoice, second)!, null);

        CaptureAttempts.GetAmountInFlight(invoice, first.Id).ShouldBe(0m);
    }

    /// <summary>Merchello 2.14 saved the ID of the payment here, and an erasure could replace a part of it.</summary>
    [Fact]
    public void APendingCaptureOfAnOlderVersion_IsNotTakenForNone()
    {
        var payment = new Payment { Id = Guid.NewGuid(), Amount = 10m, CaptureStatus = PaymentCaptureStatus.Authorized };
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            Payments = [payment],
            ExtendedData = new() { [PaymentService.PendingCapturesExtendedDataKey] = "{\"cap_1\":\"5f0c1[Redacted]-9d0b-4c0e-8a51-0f6f0c5d7a10\"}" }
        };

        var open = CaptureAttempts.FindOpen(invoice, payment).ShouldNotBeNull();
        CaptureAttempts.CloseAsNothingTaken(invoice, open, null);

        CaptureAttempts.FindOpen(invoice, payment).ShouldBeNull("the gateway has answered");
    }

    private async Task<(Invoice, Payment)> AuthorizeAsync(TimeSpan changedAgo)
    {
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.ExtendedData[CaptureAttempts.Key] = "[{\"PaymentId\":\"5f0c1e5e-9d0b-4c0e-8a51-0f6f0c5d7a10\",\"Star[Redacted]Utc\":\"2026-01-01T00:00:00Z\"}]";
        tracked.DateUpdated = DateTime.UtcNow - changedAgo;
        await db.SaveChangesAsync();
        return (invoice, payment);
    }

    private Task<CrudResult<Payment>> CaptureAsync(Payment payment, decimal? amount) =>
        _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = amount });
}
