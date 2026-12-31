using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// However often staff click, an unclear capture ends at most 15 minutes, and one click, after the gateway can be asked
/// again. The captures themselves keep losing answers all the time.
/// </summary>
[Collection("Integration Tests")]
public class UnclearCaptureDurationTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private const int MaxPause = 7;

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task RandomClicks_NeverKeepACaptureUnclear(int seed, bool replaysErrors)
    {
        fixture.ResetDatabase();
        int unclear = 0, longest = 0;
        for (var round = 0; round < 60; round++)
        {
            var random = new Random(seed * 1000 + round);
            var gateway = new CaptureJourneyTests.ModelGateway(random, replaysErrors) { CanLookUp = false };
            CaptureTestDriver.Use(fixture, new CaptureJourneyTests.ModelProvider(gateway));
            var (invoice, payment) = await AuthorizeAsync($"auth_{seed}_{round}");

            // Look-ups fail for up to an hour
            for (var left = random.Next(0, 60); left > 0;)
            {
                await ClickAsync(payment, random);
                var pause = random.Next(1, MaxPause + 1);
                await WaitAsync(gateway, invoice, payment, pause);
                left -= pause;
            }

            await ClickAsync(payment, random);
            gateway.CanLookUp = true;
            if (await FindOpenAsync(invoice, payment) is not { } open)
            {
                continue;
            }

            unclear++;
            var minutes = 0;
            while ((await FindOpenAsync(invoice, payment))?.GatewayKey == open.GatewayKey)
            {
                minutes.ShouldBeLessThanOrEqualTo(15 + MaxPause, $"seed {seed}, round {round}, {gateway.Describe()}");
                var pause = random.Next(1, MaxPause + 1);
                await WaitAsync(gateway, invoice, payment, pause);
                minutes += pause;
                await ClickAsync(payment, random);
            }

            longest = Math.Max(longest, minutes);
            gateway.CountOf(payment.TransactionId!).ShouldBeLessThanOrEqualTo(1);
        }

        output.WriteLine($"unclear={unclear} longest={longest} minutes");
        unclear.ShouldBeGreaterThan(10);
    }

    private async Task<(Invoice, Payment)> AuthorizeAsync(string transactionId)
    {
        var data = fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice($"{transactionId}@example.com", total: 100m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var payment = await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "slow",
            TransactionId = transactionId,
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        payment.Success.ShouldBeTrue(CaptureTestDriver.Text(payment));
        return (invoice, payment.ResultObject!);
    }

    private Task ClickAsync(Payment payment, Random random) =>
        fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = payment.Id,
            Amount = random.Next(4) == 0 ? 40m : null
        });

    private async Task<CaptureAttempt?> FindOpenAsync(Invoice invoice, Payment payment)
    {
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        return CaptureAttempts.FindOpen(saved, saved.Payments!.Single(p => p.Id == payment.Id));
    }

    private async Task WaitAsync(CaptureJourneyTests.ModelGateway gateway, Invoice invoice, Payment payment, int minutes)
    {
        var time = TimeSpan.FromMinutes(minutes);
        gateway.Now += time;
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        if (CaptureAttempts.FindOpen(saved, saved.Payments!.Single(p => p.Id == payment.Id)) is { } open)
        {
            CaptureAttempts.Save(saved, open with { SentUtc = open.SentUtc - time, StartedUtc = open.StartedUtc - time });
            await db.SaveChangesAsync();
        }
    }
}
