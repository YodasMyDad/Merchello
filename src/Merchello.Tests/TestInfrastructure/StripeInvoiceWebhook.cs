using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Tests.Payments.Providers;
using Stripe;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// An invoice.paid event of Stripe, read by the real payment provider. Amounts are in minor units.
/// </summary>
internal sealed record StripeInvoiceWebhook
{
    public required string SubscriptionId { get; init; }

    /// <summary>https://docs.stripe.com/api/invoices/object#invoice_object-billing_reason</summary>
    public required string Reason { get; init; }

    public long Paid { get; init; }

    public long Total { get; init; }

    /// <summary>The date that Merchello puts in the metadata of a subscription when a delivery is skipped.</summary>
    public DateTime? SkippedUntil { get; init; }

    /// <summary>Stripe Tax works out the tax of the subscription, and reports it.</summary>
    public bool HasAutomaticTax { get; init; }

    public List<StripeInvoiceWebhookLine> Lines { get; init; } = [];

    public string InvoiceId { get; init; } = $"in_{Guid.NewGuid():N}";

    public async Task<WebhookProcessingResult> SendAsync()
    {
        var (payload, headers) = CreateRequest();
        var stripe = await new FakeStripeApi().CreateProviderAsync();
        return await stripe.ProcessWebhookAsync(payload, headers);
    }

    /// <summary>The body and the signature, as Stripe sends them to a shop that uses <see cref="FakeStripeApi"/>.</summary>
    public (string Payload, Dictionary<string, string> Headers) CreateRequest()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = JsonSerializer.Serialize(new
        {
            id = $"evt_{Guid.NewGuid():N}",
            @object = "event",
            type = "invoice.paid",
            created = now,
            data = new
            {
                @object = new
                {
                    id = InvoiceId,
                    @object = "invoice",
                    billing_reason = Reason,
                    currency = "gbp",
                    customer = "cus_1",
                    automatic_tax = new { enabled = HasAutomaticTax },
                    amount_due = Paid,
                    amount_paid = Paid,
                    amount_remaining = 0,
                    subtotal = Lines.Sum(line => line.Amount),
                    total = Total,
                    starting_balance = Paid - Total,
                    status = "paid",
                    period_start = now,
                    period_end = now,
                    parent = new
                    {
                        type = "subscription_details",
                        subscription_details = new
                        {
                            subscription = SubscriptionId,
                            metadata = SkippedUntil is { } until
                                ? new Dictionary<string, string> { ["merchello_skip_until_utc"] = until.ToString("O") }
                                : []
                        }
                    },
                    lines = new
                    {
                        @object = "list",
                        data = Lines.Select(line => new
                        {
                            id = $"il_{Guid.NewGuid():N}",
                            @object = "line_item",
                            amount = line.Amount,
                            subtotal = line.Subtotal ?? line.Amount,
                            currency = "gbp",
                            quantity = line.Quantity,
                            period = new { start = ToSeconds(line.Start), end = ToSeconds(line.End) },
                            parent = line.IsExtraItem
                                ? (object)new { type = "invoice_item_details", invoice_item_details = new { invoice_item = "ii_1", proration = line.IsProration } }
                                : new { type = "subscription_item_details", subscription_item_details = new { subscription_item = "si_1", proration = line.IsProration } }
                        })
                    }
                }
            }
        });
        return (payload, new Dictionary<string, string> { ["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(payload, "whsec_fake") });
    }

    private static long ToSeconds(DateTime? time) => new DateTimeOffset(DateTime.SpecifyKind(time ?? DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
