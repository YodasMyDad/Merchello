using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Configuration;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Tests.Automate.Engine;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Automate;

/// <summary>B28 and B05 together: the real Automate engine, the real payment service, and a gateway that keeps keys.</summary>
[Collection("Integration Tests")]
public class CapturePaymentEngineTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public CapturePaymentEngineTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        _fixture.ResetDatabase();
    }

    /// <summary>An unclear first answer, then the retry of the step. The order was edited from 100 to 60.</summary>
    [Theory]
    [InlineData(null, 60)]
    [InlineData("25", 25)]
    public async Task ACaptureInALoop_TakesWhatTheOrderOwesOnceAndSendsOneKeyInItsRetry(string? amount, int expected)
    {
        var gateway = new KeyGateway();
        CaptureTestDriver.Use(_fixture, gateway);
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);
        await _fixture.DbContext.Invoices.Where(i => i.Id == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, 60m).SetProperty(i => i.SubTotal, 60m));
        _fixture.DbContext.ChangeTracker.Clear();

        var harness = await RunAsync(payment, amount, rounds: 2);

        _output.WriteLine($"keys={string.Join(",", gateway.Requests.Select(r => $"{r.IdempotencyKey}:{r.Amount}"))} | {string.Join(" | ", harness)}");
        gateway.Taken.ShouldBe(expected);
        gateway.Requests.Count.ShouldBeGreaterThanOrEqualTo(2);
        gateway.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        var saved = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
        saved.CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
        saved.Amount.ShouldBe(expected);
    }

    /// <summary>A binding that finds nothing must stop the step, not capture what the order owes.</summary>
    [Fact]
    public async Task AnAmountBindingThatFindsNothing_SendsNothing()
    {
        var gateway = new KeyGateway { FailFirst = false };
        CaptureTestDriver.Use(_fixture, gateway);
        var (_, payment) = await CaptureTestDriver.AuthorizeAsync(_fixture, 100m);

        var failures = await RunAsync(payment, "${ steps.nothing.amount }", rounds: 1);

        _output.WriteLine(string.Join(" | ", failures));
        gateway.Requests.ShouldBeEmpty();
        failures.ShouldNotBeEmpty();
    }

    private async Task<IReadOnlyList<string>> RunAsync(Payment payment, string? amount, int rounds)
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => _fixture.GetService<IPaymentService>())
            .BuildServiceProvider();
        await using var harness = new AutomationEngineHarness(infrastructure => [new CapturePaymentAction(infrastructure, services.GetRequiredService<IServiceScopeFactory>())]);
        var builder = new StepConfigurationBuilder().WithActionAlias(MerchelloAutomateConstants.ActionAliases.CapturePayment).WithName("capture")
            .WithErrorBehavior(StepErrorBehavior.Retry)
            .WithSetting("paymentId", payment.Id.ToString());
        if (amount != null)
        {
            builder = builder.WithSetting("amount", amount);
        }

        var capture = builder.Build();
        var loop = new StepConfigurationBuilder().WithActionAlias("umbracoAutomate.while").WithName("loop").WithSetting("maxIterations", rounds).Build();
        await harness.RunAsync(new AutomationBuilder().AddStep(loop).AddStep(capture)
            .WithTriggerConnection(loop.Id)
            .WithConnection(loop.Id, capture.Id, sourceHandle: ContainerHandles.Body)
            .Build());
        return [.. harness.FailureMessages];
    }

    private sealed class KeyGateway : PaymentProviderBase, IPaymentCaptureProvider
    {
        private readonly Dictionary<string, decimal> _done = [];

        public bool FailFirst { get; set; } = true;
        public List<PaymentCaptureRequest> Requests { get; } = [];
        public decimal Taken => _done.Values.Sum();
        public override PaymentProviderMetadata Metadata => new() { Alias = "slow", DisplayName = "Slow", SupportsAuthAndCapture = true };
        public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);
        public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];
        public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var isNew = _done.TryAdd(request.IdempotencyKey!, request.Amount ?? request.AuthorizedAmount!.Value);
            if (isNew && FailFirst)
            {
                throw new TimeoutException("The answer got lost.");
            }

            return Task.FromResult(PaymentCaptureResult.Successful("cap", _done[request.IdempotencyKey!]));
        }

        // This gateway cannot say what was captured
        public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(PaymentCaptureLookup.Unknown);
    }
}
