using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A gateway for new cards that keeps its own ledger. It charges an idempotency key once, and like WorldPay or Opayo it
/// cannot name a payment whose answer was lost.
/// </summary>
internal sealed class FakeCardGateway : PaymentProviderBase
{
    internal const string Alias = "fakecards";

    private readonly Lock _lock = new();

    internal List<FakeCardPayment> Ledger { get; } = [];

    /// <summary>What the bank says to the next new payment: <c>paid</c>, <c>declined</c> or <c>pending</c>.</summary>
    internal string NextStatus { get; set; } = "paid";

    /// <summary>The gateway does the work, but its answer never arrives.</summary>
    internal bool LosesAnswers { get; set; }

    /// <summary>The gateway refuses the request before it looks at the payment.</summary>
    internal bool Throttles { get; set; }

    /// <summary>Webhooks about payments, oldest first.</summary>
    internal List<string> Events { get; } = [];

    public override PaymentProviderMetadata Metadata => new() { Alias = Alias, DisplayName = "Fake cards" };

    public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() =>
        [new() { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields }];

    public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(PaymentSessionResult.HostedFields(Alias, "cards", "/a.js", "/s.js", sessionId: Guid.NewGuid().ToString("N")));

    public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (Throttles)
            {
                return Task.FromResult(PaymentResult.Failed("Too many requests.")); // About the request, not about the payment
            }

            var payment = Ledger.FirstOrDefault(p => p.Key == request.IdempotencyKey);
            if (payment == null)
            {
                payment = new FakeCardPayment
                {
                    Id = $"fc_{Ledger.Count + 1}",
                    Key = request.IdempotencyKey!,
                    InvoiceId = request.InvoiceId,
                    Amount = request.Amount!.Value
                };
                Ledger.Add(payment);
                Settle(payment, NextStatus);
            }

            return Task.FromResult(LosesAnswers
                ? PaymentResult.TransientFailure("No answer.")
                : payment.Status switch
                {
                    "paid" when payment.Refunded == payment.Amount => PaymentResult.Declined("The payment was refunded."),
                    "paid" => PaymentResult.Completed(payment.Id, payment.Amount),
                    "pending" => PaymentResult.Pending(payment.Id, payment.Amount),
                    _ => PaymentResult.Declined("The card was declined.")
                });
        }
    }

    public override Task<RefundResult> RefundPaymentAsync(RefundRequest request, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var payment = Ledger.Single(p => p.Id == request.TransactionId);
            var amount = request.Amount ?? payment.Amount;
            payment.Refunded += amount;
            return Task.FromResult(RefundResult.Successful($"{payment.Id}_refund_{payment.Refunded:0}", amount));
        }
    }

    public override Task<bool> ValidateWebhookAsync(string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public override Task<WebhookProcessingResult> ProcessWebhookAsync(string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default)
    {
        var news = JsonSerializer.Deserialize<FakeCardPayment>(payload)!;
        return Task.FromResult(new WebhookProcessingResult
        {
            Success = true,
            EventType = news.Status == "paid" ? WebhookEventType.PaymentCompleted : WebhookEventType.PaymentFailed,
            EventId = $"evt_{news.Id}_{news.Status}",
            TransactionId = news.Id,
            IdempotencyKey = news.Key,
            InvoiceId = news.InvoiceId,
            Amount = news.Amount,
            CurrencyCode = "USD"
        });
    }

    internal void Settle(FakeCardPayment payment, string status)
    {
        payment.Status = status;
        if (status != "pending")
        {
            Events.Add(JsonSerializer.Serialize(payment));
        }
    }
}
