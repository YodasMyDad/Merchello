using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A gateway repeats its error for the same key. Once it says, 15 minutes after the last request, that nothing was
/// captured, that capture is closed and the next one gets a new key.
/// </summary>
[Collection("Integration Tests")]
public class ReplayedCaptureErrorTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ReplayingCaptureGateway _gateway = new();

    public ReplayedCaptureErrorTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        CaptureTestDriver.Use(_fixture, _gateway);
    }

    [Fact]
    public async Task OnceTheGatewaySaysNothingWasCaptured_TheSameAmountCanBeCaptured()
    {
        var (invoice, payment) = await StartAsync();

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        _gateway.Taken.ShouldBe(100m);
        _gateway.Keys.Distinct().Count().ShouldBe(2);
        var saved = await ReadAsync(invoice);
        saved.Notes.ShouldContain(n => n.Description!.Contains("captured nothing for the earlier capture"));
        var closed = JsonSerializer.Deserialize<List<CaptureAttempt>>(saved.ExtendedData[CaptureAttempts.Key].UnwrapJsonElement()!.ToString()!)!
            .Single(a => a.GatewayKey == _gateway.Keys[0]);
        closed.State.ShouldBe(PaymentAttemptState.Failed);
        closed.ClosedBecause.ShouldNotBeNull().ShouldContain("Nothing taken");
    }

    [Fact]
    public async Task OnceTheGatewaySaysNothingWasCaptured_ItCanBeVoided()
    {
        var (invoice, payment) = await StartAsync();

        var result = await VoidAsync(payment);

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        _gateway.IsVoided.ShouldBeTrue();
        _gateway.Keys.Count.ShouldBe(1);
        CaptureAttempts.FindOpen(await ReadAsync(invoice), payment).ShouldBeNull();
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(40, true)]
    [InlineData(100, false)]
    [InlineData(40, false)]
    public async Task BeforeThat_NothingNewIsSentAndNothingIsVoided(int amount, bool canLookUp)
    {
        _gateway.CanLookUp = canLookUp;
        var (invoice, payment) = await StartAsync(canLookUp ? TimeSpan.FromMinutes(14) : TimeSpan.FromHours(19));

        var result = await CaptureAsync(payment, amount);
        var voided = await VoidAsync(payment);

        CaptureTestDriver.Text(result).ShouldContain("not known yet");
        CaptureTestDriver.Text(voided).ShouldContain("cannot be voided yet");
        _gateway.Keys.Distinct().ShouldHaveSingleItem();
        _gateway.IsVoided.ShouldBeFalse();
        CaptureAttempts.FindOpen(await ReadAsync(invoice), payment).ShouldNotBeNull();
    }

    /// <summary>Somebody clicks every minute. That must not put off the end.</summary>
    [Fact]
    public async Task ClickingEveryMinute_DoesNotStartTheWaitAgain()
    {
        var (invoice, payment) = await StartAsync(TimeSpan.Zero);
        var minutes = 0;
        while (!(await CaptureAsync(payment)).Success && minutes < 60)
        {
            minutes++;
            await AgeAsync(invoice, payment, TimeSpan.FromMinutes(1));
        }

        minutes.ShouldBe(15);
        _gateway.Keys.Count.ShouldBe(2);
        _gateway.Taken.ShouldBe(100m);
    }

    [Fact]
    public async Task AnotherAmountOrAnotherTotal_IsDecidedAgainAfterTheLookUp()
    {
        var (invoice, payment) = await StartAsync();
        _gateway.OnLookUp = async () =>
        {
            _gateway.OnLookUp = null;
            await using var db = _fixture.CreateDbContext();
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).Total = 30m;
            await db.SaveChangesAsync();
        };

        var result = await CaptureAsync(payment);

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        _gateway.Taken.ShouldBe(30m);
    }

    /// <summary>Both find out that nothing was taken. Only one may send the new capture.</summary>
    [Fact]
    public async Task TwoRequestsThatSettleItTogether_SendOneNewCapture()
    {
        for (var round = 0; round < 10; round++)
        {
            _fixture.ResetDatabase();
            var gateway = new ReplayingCaptureGateway();
            CaptureTestDriver.Use(_fixture, gateway);
            var (_, payment) = await StartAsync();
            var asked = 0;
            var both = new TaskCompletionSource();
            gateway.OnLookUp = async () =>
            {
                if (Interlocked.Increment(ref asked) == 2)
                {
                    both.TrySetResult();
                }

                await Task.WhenAny(both.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            };

            await Task.WhenAll(OnAnotherServerAsync(payment), OnAnotherServerAsync(payment));

            gateway.Taken.ShouldBe(100m);
            gateway.Keys.Count.ShouldBe(2);
        }
    }

    private Task OnAnotherServerAsync(Payment payment) => OtherServer.RunAsync(async () =>
    {
        using var scope = _fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });
    });

    /// <summary>A capture of 100 that got a 500, some time ago.</summary>
    private async Task<(Invoice, Payment)> StartAsync(TimeSpan? age = null)
    {
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        (await CaptureAsync(payment)).Success.ShouldBeFalse();
        await AgeAsync(invoice, payment, age ?? TimeSpan.FromMinutes(15));
        return (invoice, payment);
    }

    private async Task AgeAsync(Invoice invoice, Payment payment, TimeSpan time)
    {
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        var open = CaptureAttempts.FindOpen(tracked, payment).ShouldNotBeNull();
        CaptureAttempts.Save(tracked, open with { SentUtc = open.SentUtc - time, StartedUtc = open.StartedUtc - time });
        await db.SaveChangesAsync();
    }

    private async Task<Invoice> ReadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
    }

    private Task<CrudResult<Payment>> CaptureAsync(Payment payment, decimal? amount = null) =>
        _fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = amount });

    private Task<CrudResult<Payment>> VoidAsync(Payment payment) =>
        _fixture.GetService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id });
}
