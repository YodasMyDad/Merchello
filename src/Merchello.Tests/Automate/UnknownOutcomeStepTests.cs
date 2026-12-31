using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Factories;
using Merchello.Tests.Automate.Engine;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Automate runs a failed step again by default. A step that may have moved money must not move it a second time.
/// </summary>
[Collection("Integration Tests")]
public class UnknownOutcomeStepTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private readonly Mock<IPaymentProvider> _gateway = new();

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.DbContext.MerchelloStores.Add(new MerchelloStoreFactory().CreateStore("default", "Default Store", "GBP", "GB", isDefault: true));
        await fixture.DbContext.SaveChangesAsync();
        _gateway.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "gateway",
            DisplayName = "Gateway",
            SupportsRefunds = true,
            SupportsPartialRefunds = true,
            SupportsAuthAndCapture = true
        });
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("gateway", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(_gateway.Object, new PaymentProviderSetting { ProviderAlias = "gateway", IsEnabled = true }));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ARefundWithoutAClearAnswer_IsSentOnce()
    {
        var sent = 0;
        _gateway
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++sent == 1 ? RefundResult.Failure("The connection was closed.") : RefundResult.Successful("refund-2", 10m));
        var authorizer = new Mock<IMerchelloAutomateAuthorizer>();
        authorizer
            .Setup(a => a.AuthorizeRefundAsync(It.IsAny<ActionContext>(), It.IsAny<Guid>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefundAuthorizationDecision { IsAllowed = true, EffectiveCap = EffectiveRefundCap.Unlimited });
        authorizer
            .Setup(a => a.AuthorizeStoreAccessAsync(It.IsAny<IUser?>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);
        await using var harness = new AutomationEngineHarness(infrastructure =>
            [new ProcessRefundAction(infrastructure, Scopes, authorizer.Object)]);

        await harness.RunAsync(await StepAsync(MerchelloAutomateConstants.ActionAliases.ProcessRefund, PaymentCaptureStatus.Captured));

        sent.ShouldBe(1);
        harness.FailureMessages.Single().ShouldContain("not known yet whether the money went back");
    }

    /// <summary>This gateway cannot be asked what became of the capture, so nobody knows whether a second one is safe.</summary>
    [Fact]
    public async Task ACaptureThatTheGatewayCannotBeAskedAbout_IsSentOnce()
    {
        var sent = 0;
        _gateway
            .Setup(p => p.CapturePaymentAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++sent == 1
                ? new PaymentCaptureResult { Success = false, ErrorMessage = "The connection was closed." }
                : new PaymentCaptureResult { Success = true, TransactionId = "cap-2", AmountCaptured = 10m });
        await using var harness = new AutomationEngineHarness(infrastructure => [new CapturePaymentAction(infrastructure, Scopes)]);

        await harness.RunAsync(await StepAsync(MerchelloAutomateConstants.ActionAliases.CapturePayment, PaymentCaptureStatus.Authorized));

        sent.ShouldBe(1);
        harness.FailureMessages.ShouldHaveSingleItem();
    }

    private IServiceScopeFactory Scopes => fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

    private async Task<Automation> StepAsync(string action, PaymentCaptureStatus status)
    {
        var data = fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        var payment = data.CreatePayment(invoice, 100m);
        payment.PaymentProviderAlias = "gateway";
        payment.TransactionId = "tx-1";
        payment.CaptureStatus = status;
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var step = new StepConfigurationBuilder()
            .WithActionAlias(action)
            .WithName("Money")
            .WithErrorBehavior(StepErrorBehavior.Retry)
            .WithSetting("paymentId", payment.Id.ToString())
            .WithSetting("amount", 10)
            .WithSetting("reason", "Damaged item")
            .Build();
        return new AutomationBuilder().AddStep(step).WithTriggerConnection(step.Id).Build();
    }
}
