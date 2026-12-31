using System.Text.Json;
using Merchello.Core;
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
/// Merchello 2.14.2 saved a pending capture only in "Merchello:PendingCaptures", without a <see cref="CaptureAttempt"/>.
/// After an upgrade it is treated like any other open capture.
/// </summary>
[Collection("Integration Tests")]
public class PendingCaptureUpgradeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly SlowCaptureGateway _gateway = new() { IsSlow = false };

    public PendingCaptureUpgradeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        CaptureTestDriver.Use(_fixture, _gateway);
    }

    [Fact]
    public async Task ACaptureThatWasPendingBeforeTheUpgrade_IsNotSentAgain()
    {
        var (_, payment) = await SeedAsync(TimeSpan.Zero);

        var capture = await CaptureAsync(payment);
        var voided = await VoidAsync(payment);

        _gateway.Keys.Count.ShouldBe(0, CaptureTestDriver.Text(capture));
        CaptureTestDriver.Text(capture).ShouldContain("Try again in 15 minutes");
        CaptureTestDriver.Text(voided).ShouldContain("may have gone through");
    }

    [Fact]
    public async Task WhenTheGatewayHasFinishedIt_ItIsRecorded()
    {
        var (invoice, payment) = await SeedAsync(TimeSpan.FromDays(1));
        _gateway.TakeElsewhere(100m);

        var capture = await CaptureAsync(payment);

        capture.Success.ShouldBeTrue(CaptureTestDriver.Text(capture));
        _gateway.Keys.Count.ShouldBe(0);
        capture.ResultObject!.CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
        (await ReadAsync(invoice)).ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
    }

    [Fact]
    public async Task WhileTheGatewayStillHasItPending_NothingChanges()
    {
        var (invoice, payment) = await SeedAsync(TimeSpan.FromDays(1));
        _gateway.TakeElsewhere(100m);
        _gateway.IsPending = true;

        var capture = await CaptureAsync(payment);
        var voided = await VoidAsync(payment);

        CaptureTestDriver.Text(capture).ShouldContain("waiting for the payment provider to confirm it");
        CaptureTestDriver.Text(voided).ShouldContain("waiting for the payment provider to confirm it");
        _gateway.Keys.Count.ShouldBe(0);
        PaymentService.HasPendingCaptureForPayment((await ReadAsync(invoice)).ExtendedData, null, payment.Id).ShouldBeTrue();
    }

    /// <summary>The webhook that ends it was lost. The invoice can be changed meanwhile without starting the wait again.</summary>
    [Fact]
    public async Task WhenTheGatewayTookNothing_ItCanBeCapturedAgain()
    {
        var (invoice, payment) = await SeedAsync(TimeSpan.FromMinutes(10));
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            tracked.DateUpdated = DateTime.UtcNow;
            var open = CaptureAttempts.FindOpen(tracked, payment)!;
            CaptureAttempts.Save(tracked, open with { SentUtc = open.SentUtc.AddMinutes(-6) });
            await db.SaveChangesAsync();
        }

        var capture = await CaptureAsync(payment);

        capture.Success.ShouldBeTrue(CaptureTestDriver.Text(capture));
        _gateway.Taken.ShouldBe(100m);
        var saved = await ReadAsync(invoice);
        PaymentService.HasPendingCaptureForPayment(saved.ExtendedData, null, payment.Id).ShouldBeFalse();
        saved.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
    }

    [Fact]
    public async Task WhenTheGatewayTookNothing_ItCanBeVoided()
    {
        var (_, payment) = await SeedAsync(TimeSpan.FromDays(1));

        var voided = await VoidAsync(payment);

        voided.Success.ShouldBeTrue(CaptureTestDriver.Text(voided));
        _gateway.Keys.Count.ShouldBe(0);
    }

    /// <summary>What 2.14.2 saved for a pending capture.</summary>
    private async Task<(Invoice, Payment)> SeedAsync(TimeSpan age)
    {
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.ExtendedData[PaymentService.PendingCapturesExtendedDataKey] =
            JsonSerializer.Serialize(new Dictionary<string, string> { ["cap_old"] = payment.Id.ToString("D") });
        tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = (DateTime.UtcNow - age).ToString("O");
        tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentProviderAlias] = "slow";
        tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentTransactionId] = "cap_old";
        tracked.DateUpdated = DateTime.UtcNow - age;
        await db.SaveChangesAsync();
        return (invoice, payment);
    }

    private async Task<Invoice> ReadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
    }

    private Task<CrudResult<Payment>> CaptureAsync(Payment payment) =>
        _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });

    private Task<CrudResult<Payment>> VoidAsync(Payment payment) =>
        _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });
}
