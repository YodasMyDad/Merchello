using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Returns;

/// <summary>Two servers: staff refund a return while someone else captures the rest of the same order.</summary>
[Collection("Integration Tests")]
public class ReturnAndCaptureTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnRefundAndCapture_BothAreSavedAndNothingIsTakenTwice(bool isFirstAnswerLost)
    {
        var problems = new List<string>();
        for (var round = 0; round < 15; round++)
        {
            fixture.ResetDatabase();
            var gateway = new SlowCaptureGateway { IsSlow = isFirstAnswerLost };
            CaptureTestDriver.Use(fixture, gateway);
            var refunds = FakeRefundGateway.Register(fixture, "card");
            var scenario = await new ReturnScenario(fixture).ReceiveAsync(100m, [("card", 60m)]);
            var auth = (await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = scenario.Invoice.Id, ProviderAlias = "slow", TransactionId = $"auth_{round}", Amount = 70m,
                CurrencyCode = scenario.Invoice.CurrencyCode, CaptureStatus = PaymentCaptureStatus.Authorized
            })).ResultObject!;
            if (isFirstAnswerLost)
            {
                await fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = auth.Id });
                gateway.CompleteTheFirst();
            }

            var results = await Task.WhenAll(
                OnServer(async s => { var r = await s.GetRequiredService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = auth.Id }); return $"capture {r.Success} {CaptureTestDriver.Text(r)}"; }),
                OnServer(async s => { var r = await s.GetRequiredService<IReturnService>().ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, OverrideRefundAmount = 50m }); return $"return {r.Success} {CaptureTestDriver.Text(r)}"; }));
            var again = await fixture.GetService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = auth.Id });

            await using var db = fixture.CreateDbContext();
            var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == scenario.Invoice.Id).ToListAsync();
            var captured = payments.Single(p => p.Id == auth.Id);
            var refunded = payments.Where(p => p.PaymentType != PaymentType.Payment).Sum(p => Math.Abs(p.Amount));
            var line = $"{round}: taken={gateway.Taken} saved={captured.CaptureStatus}/{captured.Amount} refunded={refunded} again={again.Success} | {string.Join(" | ", results)}";
            output.WriteLine(line);
            if (gateway.Taken != 40m || captured.CaptureStatus != PaymentCaptureStatus.Captured || captured.Amount != 40m || refunded != 50m || refunds.TotalRefunded != 50m || results.Any(r => r.Contains("THREW"))) problems.Add(line);
        }

        problems.ShouldBeEmpty();
    }

    private Task<string> OnServer(Func<IServiceProvider, Task<string>> work) => OtherServer.RunAsync(async () =>
    {
        using var scope = fixture.CreateScope();
        try
        {
            return await work(scope.ServiceProvider);
        }
        catch (Exception ex)
        {
            return $"THREW {ex.GetBaseException().Message}";
        }
    });
}
