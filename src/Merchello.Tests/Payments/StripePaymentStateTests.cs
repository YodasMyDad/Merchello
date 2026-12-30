using System.Net;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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

    [Theory]
    [InlineData("payment_intent.succeeded", "succeeded", true)]
    [InlineData("payment_intent.succeeded", "succeeded", false)]
    [InlineData("payment_intent.amount_capturable_updated", "requires_capture", true)]
    public async Task ACardKeptForOneOrder_ComesWithItsPayment_AndIsSavedForNobody(string eventType, string status, bool isKeptForOrder)
    {
        var saved = new Mock<ISavedPaymentMethodService>(MockBehavior.Strict);
        _harness.SavedMethods = saved.Object;
        _invoice = await _harness.CreateInvoiceAsync();
        var intent = JsonNode.Parse(Intent(status))!;
        intent["id"] = "pi_2";
        intent["amount_received"] = status == "succeeded" ? 10000 : 0;
        intent["amount_capturable"] = status == "succeeded" ? 0 : 10000;
        intent["customer"] = "cus_order";
        intent["payment_method"] = "pm_order";
        if (isKeptForOrder)
        {
            intent["metadata"]!["merchelloMethodKeptFor"] = "order";
        }

        _harness.Gateway = _ => GatewayWebhookHarness.Json(intent.ToJsonString());
        _harness.Published.Published.Clear();

        (await PostAsync(eventType, intent.ToJsonString())).ShouldBe(200);

        var payment = _harness.Published.Published.OfType<PaymentCreatedNotification>().ShouldHaveSingleItem().Payment;
        payment.TransactionId.ShouldBe("pi_2");
        var card = payment.PaymentResult?.VaultedMethodDetails;
        (card?.ProviderMethodId).ShouldBe(isKeptForOrder ? "pm_order" : null);
        (card?.ProviderCustomerId).ShouldBe(isKeptForOrder ? "cus_order" : null);
    }

    private Task<int> PostFailureAsync() => PostAsync("payment_intent.payment_failed", Intent("requires_payment_method"));

    private Task<int> PostAsync(string eventType, string intent)
    {
        var payload = $$$"""{"id":"evt_1","object":"event","api_version":"2025-01-01","type":"{{{eventType}}}","data":{"object":{{{intent}}}}}""";
        return _harness.PostAsync(
            "stripe",
            payload,
            new Dictionary<string, string> { ["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(payload, Secret) });
    }

    private string Intent(string status) =>
        $$$$"""{"id":"pi_1","object":"payment_intent","amount":10000,"currency":"gbp","status":"{{{{status}}}}","metadata":{"invoiceId":"{{{{_invoice.Id}}}}"}}""";
}
