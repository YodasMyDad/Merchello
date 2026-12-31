using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A stand-in for the Stripe API that treats idempotency keys as documented: the same key with the same parameters
/// repeats the first answer, and with other parameters it is refused with an <c>idempotency_error</c>.
/// See https://docs.stripe.com/api/idempotent_requests
/// </summary>
internal sealed class FakeStripeApi : HttpMessageHandler
{
    private readonly Dictionary<string, (string Request, HttpStatusCode Status, string Answer)> _answers = [];
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private int _created = 1700000000;

    internal List<JsonObject> PaymentIntents { get; } = [];

    internal List<JsonObject> Refunds { get; } = [];

    internal List<JsonObject> Subscriptions { get; } = [];

    /// <summary>What Stripe would send to the webhook, oldest first.</summary>
    internal List<JsonObject> Events { get; } = [];

    /// <summary>
    /// The status a new payment, refund or subscription gets. With <c>declined</c> the bank refuses the card.
    /// </summary>
    internal string NextStatus { get; set; } = "succeeded";

    /// <summary>Stripe does the work, but its answer never arrives.</summary>
    internal bool LosesAnswers { get; set; }

    /// <summary>Stripe does the work and then answers with a server error, which it repeats for the same key.</summary>
    internal bool FailsAfterTheWork { get; set; }

    /// <summary>Objects can be created, but not looked up.</summary>
    internal bool HidesObjects { get; set; }

    /// <summary>
    /// Requests come from a version of Merchello that did not put the idempotency key in the metadata.
    /// </summary>
    internal bool SentWithoutKeyMetadata { get; set; }

    /// <summary>Another request with the same key is still running.</summary>
    internal bool IsKeyInUse { get; set; }

    /// <summary>
    /// Refuses every request before it starts, so nothing is stored for its key.
    /// See https://docs.stripe.com/error-low-level
    /// </summary>
    internal (HttpStatusCode Status, string Type)? Refusal { get; set; }

    /// <summary>Stripe does the work, but a proxy on the way back answers "gateway timeout". The client does not retry.</summary>
    internal bool TimesOutAtTheProxy { get; set; }

    /// <summary>Runs before each request. A test can change here what goes wrong.</summary>
    internal Action? OnRequest { get; set; }

    /// <summary>Runs when payments are looked up, for what happens at the same moment elsewhere.</summary>
    internal Func<Task>? OnLookup { get; set; }

    /// <summary>What the last change of a subscription asked for.</summary>
    internal Dictionary<string, string>? LastSubscriptionUpdate { get; private set; }

    /// <summary>Stripe keeps a key for a day at least. See https://docs.stripe.com/api/idempotent_requests</summary>
    internal void ForgetsKeys() => _answers.Clear();

    internal IEnumerable<JsonObject> Charges => PaymentIntents.Where(p => p["status"]!.GetValue<string>() == "succeeded");

    internal async Task<StripePaymentProvider> CreateProviderAsync()
    {
        var provider = new StripePaymentProvider(
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" })),
            NullLogger<StripePaymentProvider>.Instance,
            new SingleClientFactory(this));
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_fake",
            ["publishableKey"] = "pk_test_fake",
            ["webhookSecret"] = "whsec_fake"
        }));
        return provider;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            OnRequest?.Invoke();
            var response = await AnswerAsync(request, cancellationToken);
            if (!TimesOutAtTheProxy || request.Method == HttpMethod.Get)
            {
                return response;
            }

            response.Dispose();
            response = Json(HttpStatusCode.GatewayTimeout, Error("api_error", "Gateway timeout."));
            response.Headers.Add("Stripe-Should-Retry", "false");
            return response;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Refusal is { } refusal)
        {
            return Json(refusal.Status, Error(refusal.Type, "Try again later."));
        }

        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get)
        {
            return await GetAsync(request.RequestUri);
        }

        var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var key = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.First() : Guid.NewGuid().ToString();
        if (IsKeyInUse)
        {
            return Json(HttpStatusCode.Conflict, Error("invalid_request_error", "Another request with this key is running.", "idempotency_key_in_use"));
        }

        if (SentWithoutKeyMetadata)
        {
            body = string.Join('&', body.Split('&').Where(pair => !pair.Contains("merchelloIdempotencyKey", StringComparison.Ordinal)));
        }

        var fullRequest = $"{path}?{body}";
        var isReplayed = _answers.ContainsKey(key);
        if (!_answers.TryGetValue(key, out var answer))
        {
            var (status, json) = Post(path, ParseForm(body));
            if (FailsAfterTheWork)
            {
                (status, json) = (HttpStatusCode.InternalServerError, Error("api_error", "Something went wrong."));
            }

            _answers[key] = answer = (fullRequest, status, json);
        }
        else if (answer.Request != fullRequest)
        {
            return Json(
                HttpStatusCode.BadRequest,
                Error("idempotency_error", "Keys for idempotent requests can only be used with the same parameters they were first used with."));
        }

        if (LosesAnswers)
        {
            throw new HttpRequestException("The connection was closed.");
        }

        var response = Json(answer.Status, answer.Answer);
        if (isReplayed)
        {
            response.Headers.Add("Idempotent-Replayed", "true");
        }

        return response;
    }

    /// <summary>Gives money back in the Stripe dashboard.</summary>
    internal JsonObject Refund(JsonObject intent, long amount)
    {
        var charge = intent["latest_charge"] as JsonObject;
        if (charge == null)
        {
            intent["latest_charge"] = charge = new JsonObject
            {
                ["id"] = $"ch_{intent["id"]}",
                ["object"] = "charge",
                ["amount_refunded"] = 0L
            };
        }

        var refunded = charge["amount_refunded"]!.GetValue<long>() + amount;
        charge["amount_refunded"] = refunded;
        charge["refunded"] = refunded >= intent["amount"]!.GetValue<long>();
        var refund = new JsonObject
        {
            ["id"] = $"re_{++_created}",
            ["object"] = "refund",
            ["status"] = "succeeded",
            ["amount"] = amount,
            ["currency"] = intent["currency"]!.GetValue<string>(),
            ["payment_intent"] = intent["id"]!.GetValue<string>(),
            ["charge"] = charge["id"]!.GetValue<string>()
        };
        Refunds.Add(refund);
        AddEvent("refund.created", refund);
        return refund;
    }

    /// <summary>The bank or the shopper ends a payment that was still open.</summary>
    internal void Settle(JsonObject intent, string status)
    {
        intent["status"] = status;
        intent["amount_received"] = status == "succeeded" ? intent["amount"]!.GetValue<long>() : 0L;
        AddStatusEvent(intent);
    }

    private void AddStatusEvent(JsonObject intent)
    {
        var type = intent["status"]!.GetValue<string>() switch
        {
            "succeeded" => "payment_intent.succeeded",
            "canceled" => "payment_intent.canceled",
            "requires_payment_method" => "payment_intent.payment_failed",
            _ => null
        };
        if (type != null)
        {
            AddEvent(type, intent);
        }
    }

    private void AddEvent(string type, JsonObject about) => Events.Add(new JsonObject
    {
        ["id"] = $"evt_{++_created}",
        ["object"] = "event",
        ["type"] = type,
        ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["data"] = new JsonObject { ["object"] = about.DeepClone() }
    });

    private async Task<HttpResponseMessage> GetAsync(Uri uri)
    {
        var path = uri.AbsolutePath;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var objects = parts[1] switch
        {
            "payment_intents" => PaymentIntents,
            "refunds" => Refunds,
            "subscriptions" => Subscriptions,
            _ => []
        };
        if (parts.Length == 2)
        {
            if (OnLookup is { } onLookup)
            {
                await onLookup();
            }

            var filters = ParseForm(uri.Query.TrimStart('?'))
                .Where(f => f.Key is "charge" or "payment_intent" or "customer")
                .ToList();
            var newestFirst = HidesObjects
                ? []
                : objects.AsEnumerable()
                    .Reverse()
                    .Where(o => filters.All(f => o[f.Key]?.GetValue<string>() == f.Value))
                    .Select(o => o.DeepClone())
                    .ToArray();
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["object"] = "list",
                ["has_more"] = false,
                ["url"] = path,
                ["data"] = new JsonArray(newestFirst)
            }.ToJsonString());
        }

        return !HidesObjects && objects.FirstOrDefault(o => o["id"]!.GetValue<string>() == parts[2]) is { } found
            ? Json(HttpStatusCode.OK, found.ToJsonString())
            : Json(HttpStatusCode.NotFound, Error("invalid_request_error", "No such object.", "resource_missing"));
    }

    private (HttpStatusCode Status, string Answer) Post(string path, Dictionary<string, string> form)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts[1] == "payment_intents" && parts.Length > 2)
        {
            var intent = PaymentIntents.Single(p => p["id"]!.GetValue<string>() == parts[2]);
            switch (parts.ElementAtOrDefault(3))
            {
                case "cancel" when intent["status"]!.GetValue<string>() is "succeeded" or "canceled":
                    return (HttpStatusCode.BadRequest, Error("invalid_request_error", "Cannot be canceled.", "payment_intent_unexpected_state"));
                case "cancel":
                    Settle(intent, "canceled");
                    break;
                case "capture":
                    intent["status"] = "succeeded";
                    intent["amount_received"] = form.TryGetValue("amount_to_capture", out var captured)
                        ? long.Parse(captured)
                        : intent["amount"]!.GetValue<long>();
                    break;
                default:
                    AddMetadata(intent, form);
                    break;
            }

            return (HttpStatusCode.OK, intent.ToJsonString());
        }

        if (parts[1] == "refunds" &&
            PaymentIntents.FirstOrDefault(p => p["id"]!.GetValue<string>() == form.GetValueOrDefault("payment_intent")) is { } refunded)
        {
            var remaining = refunded["amount"]!.GetValue<long>() - (refunded["latest_charge"]?["amount_refunded"]?.GetValue<long>() ?? 0L);
            var refundAmount = form.TryGetValue("amount", out var requestedAmount) ? long.Parse(requestedAmount) : remaining;
            if (remaining == 0 || refundAmount > remaining)
            {
                return (HttpStatusCode.BadRequest, Error("invalid_request_error", "Refund amount is greater than unrefunded amount.", "charge_already_refunded"));
            }

            var refund = Refund(refunded, refundAmount);
            refund["metadata"] = new JsonObject();
            AddMetadata(refund, form);
            return (HttpStatusCode.OK, refund.ToJsonString());
        }

        if (parts[1] == "subscriptions" && parts.Length > 2)
        {
            var subscription = Subscriptions.Single(s => s["id"]!.GetValue<string>() == parts[2]);
            LastSubscriptionUpdate = form;
            SetItem(subscription, form);
            return (HttpStatusCode.OK, subscription.ToJsonString());
        }

        var isDeclined = NextStatus == "declined";
        var created = new JsonObject
        {
            ["object"] = parts[1] == "payment_intents" ? "payment_intent" : parts[1].TrimEnd('s'),
            ["status"] = isDeclined ? "requires_payment_method" : NextStatus,
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["customer"] = form.GetValueOrDefault("customer"),
            ["currency"] = form.GetValueOrDefault("currency", "usd"),
            ["metadata"] = new JsonObject()
        };
        AddMetadata(created, form);
        var amount = long.Parse(form.GetValueOrDefault("amount", "0"));
        created["amount"] = amount;
        var id = ++_created;
        switch (parts[1])
        {
            case "payment_intents":
                created["id"] = $"pi_{id}";
                created["client_secret"] = $"pi_{id}_secret";
                created["amount_received"] = NextStatus == "succeeded" ? amount : 0;
                PaymentIntents.Add(created);
                AddStatusEvent(created);
                if (isDeclined)
                {
                    return (HttpStatusCode.PaymentRequired, new JsonObject
                    {
                        ["error"] = new JsonObject
                        {
                            ["type"] = "card_error",
                            ["code"] = "card_declined",
                            ["message"] = "Your card was declined.",
                            ["payment_intent"] = created.DeepClone()
                        }
                    }.ToJsonString());
                }

                break;
            case "refunds":
                created["id"] = $"re_{id}";
                created["payment_intent"] = form.GetValueOrDefault("payment_intent");
                Refunds.Add(created);
                break;
            case "subscriptions":
                created["id"] = $"sub_{id}";
                created["start_date"] = created["created"]!.DeepClone();
                SetItem(created, form);
                Subscriptions.Add(created);
                break;
            default:
                created["id"] = $"obj_{id}";
                break;
        }

        return (HttpStatusCode.OK, created.ToJsonString());
    }

    private static void SetItem(JsonObject subscription, Dictionary<string, string> form)
    {
        if (!form.TryGetValue("items[0][price_data][unit_amount]", out var amount))
        {
            // The price stays
            if (form.TryGetValue("items[0][quantity]", out var quantity) && subscription["items"]?["data"]?[0] is JsonObject item)
            {
                item["quantity"] = long.Parse(quantity);
            }

            return;
        }

        subscription["items"] = new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(new JsonObject
            {
                ["id"] = "si_1",
                ["object"] = "subscription_item",
                ["quantity"] = long.Parse(form.GetValueOrDefault("items[0][quantity]", "1")),
                ["price"] = new JsonObject
                {
                    ["id"] = "price_1",
                    ["object"] = "price",
                    ["unit_amount"] = long.Parse(amount),
                    ["product"] = form.GetValueOrDefault("items[0][price_data][product]")
                }
            })
        };
    }

    private static void AddMetadata(JsonObject target, Dictionary<string, string> form)
    {
        foreach (var (name, value) in form.Where(f => f.Key.StartsWith("metadata[", StringComparison.Ordinal)))
        {
            target["metadata"]![name["metadata[".Length..^1]] = value;
        }
    }

    private static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0].Replace('+', ' ')),
                pair => Uri.UnescapeDataString(pair.ElementAtOrDefault(1)?.Replace('+', ' ') ?? string.Empty));

    private static string Error(string type, string message, string? code = null) => JsonSerializer.Serialize(new
    {
        error = new { type, message, code }
    });

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
