using System.Net;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using EventUtility = Stripe.EventUtility;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// "Stripe doesn't guarantee the delivery of events in the order that they're generated":
/// https://docs.stripe.com/webhooks (read 2026-12-24). A payment can succeed after an attempt with another card failed.
/// </summary>
[Collection("Integration Tests")]
public class StripePaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Secret = "whsec_test";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new StripePaymentProvider(GatewayWebhookHarness.Currency, NullLogger<StripePaymentProvider>.Instance, _harness.Http),
            new Dictionary<string, string>
            {
                ["secretKey"] = "sk_test_1",
                ["publishableKey"] = "pk_test_1",
                ["webhookSecret"] = Secret
            });
        _invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(_invoice, "stripe", "pi_1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("succeeded", true)]
    [InlineData("requires_capture", true)]
    [InlineData("requires_payment_method", false)]
    public async Task LateFailure_LeavesAPaymentThatStripeSaysIsPaid(string status, bool staysPaid)
    {
        _harness.Gateway = _ => GatewayWebhookHarness.Json(Intent(status));

        (await PostFailureAsync()).ShouldBe(200);

        (await _harness.LoadAsync(_invoice)).Payments!.ShouldHaveSingleItem().PaymentSuccess.ShouldBe(staysPaid);
    }

    [Fact]
    public async Task LateFailure_ThatCannotBeCheckedNow_IsSentAgain()
    {
        _harness.Gateway = _ => GatewayWebhookHarness.Json("""{"error":{"type":"api_error","message":"down"}}""", HttpStatusCode.BadRequest);

        (await PostFailureAsync()).ShouldBe(500);

        (await _harness.LoadAsync(_invoice)).Payments!.ShouldHaveSingleItem().PaymentSuccess.ShouldBeTrue();
    }

    private Task<int> PostFailureAsync()
    {
        var payload = $$$"""{"id":"evt_1","object":"event","api_version":"2025-01-01","type":"payment_intent.payment_failed","data":{"object":{{{Intent("requires_payment_method")}}}}}""";
        return _harness.PostAsync(
            "stripe",
            payload,
            new Dictionary<string, string> { ["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(payload, Secret) });
    }

    private string Intent(string status) =>
        $$$$"""{"id":"pi_1","object":"payment_intent","amount":10000,"currency":"gbp","status":"{{{{status}}}}","metadata":{"invoiceId":"{{{{_invoice.Id}}}}"}}""";
}
