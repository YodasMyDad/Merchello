using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// One click on Stripe with every combination of faults on the first three requests, before and
/// after Stripe did the work. Counts requests and compares what Merchello says with what Stripe did.
/// </summary>
public class StripeFaultMatrixTests(ITestOutputHelper output)
{
    public enum Fault
    {
        None, Before429, Before401, Before500, Before400, BeforeConnection,
        AfterConnection, AfterTimeout, AfterCutOff, AfterTruncated, After500, After504NoRetry
    }

    [Theory]
    [InlineData("charge", false)]
    [InlineData("charge", true)]
    [InlineData("charge-manual", false)]
    [InlineData("capture", false)]
    [InlineData("capture", true)]
    [InlineData("refund", false)]
    [InlineData("refund", true)]
    [InlineData("void", false)]
    [InlineData("void", true)]
    [InlineData("subscription", false)]
    [InlineData("subscription", true)]
    public async Task OneClick(string operation, bool lookupsFail)
    {
        var faults = Enum.GetValues<Fault>();
        var findings = new ConcurrentBag<string>();
        var holds = 0;
        var cases = from a in faults from b in faults from c in faults select new[] { a, b, c };
        await Parallel.ForEachAsync(cases, new ParallelOptions { MaxDegreeOfParallelism = 400 }, async (plan, _) =>
        {
            var api = new FakeStripeApi { NextStatus = operation is "capture" or "void" or "charge-manual" ? "requires_capture" : operation == "subscription" ? "active" : "succeeded" };
            var wire = new Wire(api);
            var provider = await CreateAsync(wire);
            string? id = null;
            if (operation is "capture" or "void" or "refund")
            {
                id = (await provider.ChargeVaultedMethodAsync(Charge())).TransactionId;
            }

            wire.Start(plan, lookupsFail);
            var name = string.Join(',', plan);
            try
            {
                var (success, isUnclear, message, isDone, times) = await RunAsync(provider, api, operation, id);
                if (times > 1) findings.Add($"DOUBLED x{times}: {name}: {message}");
                if (isDone && !success && !isUnclear) findings.Add($"DONE BUT 'FAILED': {name}: {message}");
                if (!isDone && success) findings.Add($"NOT DONE BUT 'OK': {name}");
                if (!success && isUnclear) Interlocked.Increment(ref holds);
            }
            catch (Exception ex)
            {
                findings.Add($"THROWS {ex.GetType().Name}: {name}: {ex.Message}");
            }

            var others = wire.Posts.Where(p => p.Key == null || p.Key != wire.Posts[0].Key).ToList();
            wire.Posts.RemoveAll(others.Contains);
            if (wire.Posts.Count > 3) findings.Add($"{wire.Posts.Count} REQUESTS: {name}");
            if (wire.Posts.Select(p => p.Key).Distinct().Count() > 1) findings.Add($"KEYS DIFFER: {name}");
            if (wire.Posts.Select(p => p.Body).Distinct().Count() > 1) findings.Add($"BODIES DIFFER: {name}");
            if (operation != "void" && wire.Posts.Any(p => string.IsNullOrEmpty(p.Key))) findings.Add($"NO KEY: {name}");
        });

        output.WriteLine($"{operation} lookupsFail={lookupsFail}: {faults.Length * faults.Length * faults.Length} plans, {holds} unclear, {findings.Count} findings");
        foreach (var line in findings.GroupBy(f => f.Split(':')[0] + " | first fault " + f.Split(": ").ElementAtOrDefault(1)?.Split(',')[0] + " | " + f.Split(": ").Skip(2).FirstOrDefault()).OrderBy(g => g.Key, StringComparer.Ordinal)) output.WriteLine($"  {line.Count()} x {line.Key} | e.g. {line.First()}");
        findings.ShouldBeEmpty();
    }

    private static async Task<(bool, bool, string?, bool, int)> RunAsync(StripePaymentProvider provider, FakeStripeApi api, string operation, string? id)
    {
        const string look = "gave no clear answer";
        switch (operation)
        {
            case "charge" or "charge-manual":
                var p = await provider.ChargeVaultedMethodAsync(Charge());
                return (p.Success, p.IsTransientFailure, p.ErrorMessage, api.PaymentIntents.Count > 0, api.PaymentIntents.Count);
            case "capture":
                var c = await provider.CapturePaymentAsync(id!, 10m, "USD");
                return (c.Success, c.ErrorMessage?.Contains(look) == true, c.ErrorMessage, api.Charges.Any(), api.Charges.Count());
            case "void":
                var v = await provider.VoidPaymentAsync(id!);
                var isCanceled = api.PaymentIntents[0]["status"]!.GetValue<string>() == "canceled";
                return (v.Success, v.ErrorMessage?.Contains(look) == true, v.ErrorMessage, isCanceled, isCanceled ? 1 : 0);
            case "refund":
                var r = await provider.RefundPaymentAsync(new RefundRequest { PaymentId = Guid.NewGuid(), TransactionId = id!, Amount = 10m, CurrencyCode = "USD", IdempotencyKey = "refund-1" });
                return (r.Success, r.ErrorMessage?.Contains(look) == true, r.ErrorMessage, api.Refunds.Count > 0, api.Refunds.Count);
            default:
                var s = await provider.CreateSubscriptionAsync(new CreateProviderSubscriptionRequest
                {
                    CustomerId = Guid.NewGuid(), CustomerEmail = "shopper@example.com", ProviderCustomerId = "cus_1", ProviderPaymentMethodId = "pm_1",
                    ProductId = Guid.NewGuid(), PlanName = "Monthly", ProviderPlanId = "price_1", UnitAmount = 10m, CurrencyCode = "USD",
                    BillingInterval = BillingInterval.Monthly, BillingIntervalCount = 1,
                    Metadata = new Dictionary<string, string> { ["idempotencyKey"] = "sub-1" }
                });
                return (s.Success, s.ErrorMessage?.Contains(look) == true || s.ErrorMessage?.Contains("may already have") == true, s.ErrorMessage, api.Subscriptions.Count > 0, api.Subscriptions.Count);
        }
    }

    private static ChargeVaultedMethodRequest Charge() => new()
    {
        InvoiceId = Guid.Parse("11111111-1111-1111-1111-111111111111"), CustomerId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        ProviderMethodId = "pm_1", ProviderCustomerId = "cus_1", Amount = 25m, CurrencyCode = "USD", IdempotencyKey = "key"
    };

    private static async Task<StripePaymentProvider> CreateAsync(HttpMessageHandler handler)
    {
        var provider = new StripePaymentProvider(
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" })),
            NullLogger<StripePaymentProvider>.Instance,
            new Factory(handler));
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_fake", ["publishableKey"] = "pk_test_fake", ["webhookSecret"] = "whsec_fake"
        }));
        return provider;
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Wire(FakeStripeApi api) : DelegatingHandler(api)
    {
        private Fault[]? _plan;
        private bool _lookupsFail;

        internal List<(string? Key, string Body)> Posts { get; } = [];

        internal void Start(Fault[] plan, bool lookupsFail)
        {
            _plan = plan;
            _lookupsFail = lookupsFail;
            Posts.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_plan == null) return await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Get)
            {
                return _lookupsFail ? Error(HttpStatusCode.ServiceUnavailable, "api_error") : await base.SendAsync(request, cancellationToken);
            }

            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Posts.Add((request.Headers.TryGetValues("Idempotency-Key", out var k) ? k.First() : null, request.RequestUri + "?" + body));
            var fault = Posts.Count <= _plan.Length ? _plan[Posts.Count - 1] : Fault.None;
            switch (fault)
            {
                case Fault.Before429: return Error(HttpStatusCode.TooManyRequests, "rate_limit_error");
                case Fault.Before401: return Error(HttpStatusCode.Unauthorized, "invalid_request_error");
                case Fault.Before500: return Error(HttpStatusCode.InternalServerError, "api_error");
                case Fault.Before400: return Error(HttpStatusCode.BadRequest, "invalid_request_error");
                case Fault.BeforeConnection: throw new HttpRequestException("refused");
            }

            var answer = await base.SendAsync(request, cancellationToken);
            switch (fault)
            {
                case Fault.AfterConnection: throw new HttpRequestException("reset");
                case Fault.AfterTimeout: throw new TaskCanceledException("timed out", new TimeoutException());
                case Fault.AfterCutOff: return new HttpResponseMessage(answer.StatusCode) { Content = new StreamContent(new Broken()) };
                case Fault.AfterTruncated:
                    var text = await answer.Content.ReadAsStringAsync(cancellationToken);
                    return new HttpResponseMessage(answer.StatusCode) { Content = new StringContent(text[..(text.Length / 2)], Encoding.UTF8, "application/json") };
                case Fault.After500: return Error(HttpStatusCode.InternalServerError, "api_error");
                case Fault.After504NoRetry:
                    var response = Error(HttpStatusCode.GatewayTimeout, "api_error");
                    response.Headers.Add("Stripe-Should-Retry", "false");
                    return response;
                default: return answer;
            }
        }

        private static HttpResponseMessage Error(HttpStatusCode status, string type) => new(status)
        {
            Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["type"] = type, ["message"] = "m" } }.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private sealed class Broken : MemoryStream
    {
        private bool _isStarted;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Next(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Next(buffer.AsSpan(offset, count)));

        public override int Read(byte[] buffer, int offset, int count) => Next(buffer.AsSpan(offset, count));

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => throw new IOException("cut off");

        private int Next(Span<byte> buffer)
        {
            if (_isStarted) throw new IOException("cut off");
            _isStarted = true;
            buffer[0] = (byte)'{';
            return 1;
        }
    }
}
