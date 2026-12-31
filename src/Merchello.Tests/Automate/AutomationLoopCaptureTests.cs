using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Configuration;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Automate.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Testing.Builders;
using WorkflowCore.Models;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// The key that Capture Payment sends with each capture, from automations that run through the real Umbraco Automate
/// engine. The payment service is not real.
/// </summary>
public class AutomationLoopCaptureTests
{
    /// <summary>
    /// Two loops share the step, and the first has another step in its body. Each step fails once after its capture.
    /// </summary>
    [Fact]
    public async Task TwoLoopsThatShareOneCapture_SendTheirOwnKeyInEachRoundAndTheSameKeyInARetry()
    {
        var paymentId = Guid.NewGuid();
        var keys = new List<string>();
        var payments = new Mock<IPaymentService>();
        payments
            .Setup(p => p.CapturePaymentAsync(It.IsAny<CapturePaymentParameters>(), It.IsAny<CancellationToken>()))
            .Callback((CapturePaymentParameters parameters, CancellationToken _) => keys.Add(parameters.IdempotencyKey!))
            .ReturnsAsync(new CrudResult<Payment> { ResultObject = new Payment { Id = paymentId, Amount = 10m, PaymentSuccess = true } });
        await using var services = new ServiceCollection().AddSingleton(payments.Object).BuildServiceProvider();
        var visit = string.Empty;
        var failOnce = new FailAfterSuccessMiddleware(_ => visit);
        await using var harness = new AutomationEngineHarness(
            infrastructure => [new CapturePaymentAction(infrastructure, services.GetRequiredService<IServiceScopeFactory>())],
            failOnce);
        harness.OnStep = step => visit = step.ExecutionPointer.Id;

        var capture = CreateStep(MerchelloAutomateConstants.ActionAliases.CapturePayment)
            .WithErrorBehavior(StepErrorBehavior.Retry)
            .WithSetting("paymentId", paymentId.ToString())
            .WithSetting("amount", 10)
            .Build();
        var first = CreateStep("umbracoAutomate.while").WithSetting("maxIterations", 2).Build();
        var second = CreateStep("umbracoAutomate.while").WithSetting("maxIterations", 2).Build();
        var other = CreateStep("umbracoAutomate.parallel").Build();
        var workflow = await harness.RunAsync(new AutomationBuilder()
            .AddStep(first).AddStep(second).AddStep(other).AddStep(capture)
            .WithTriggerConnection(first.Id)
            .WithConnection(first.Id, other.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(first.Id, capture.Id, sourceHandle: ContainerHandles.Body)
            .WithConnection(first.Id, second.Id, sourceHandle: ContainerHandles.Done)
            .WithConnection(second.Id, capture.Id, sourceHandle: ContainerHandles.Body)
            .Build());

        workflow.Status.ShouldBe(WorkflowStatus.Complete, string.Join(" | ", harness.FailureMessages));
        keys.Count.ShouldBe(8);
        keys.GroupBy(key => key).Select(group => group.Count()).ShouldBe([2, 2, 2, 2]);
    }

    private static StepConfigurationBuilder CreateStep(string alias) =>
        new StepConfigurationBuilder().WithActionAlias(alias).WithName(alias);
}
