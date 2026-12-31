using System.Net;
using System.Net.Http;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Mollie.Models;

namespace Merchello.Core.Payments.Providers.Mollie;

public partial class MolliePaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Mollie keeps keys for an hour: https://docs.mollie.com/reference/api-idempotency</remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromMinutes(50);

    /// <remarks>https://docs.mollie.com/reference/list-captures</remarks>
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var uri = AppendTestModeQueryIfNeeded($"payments/{Uri.EscapeDataString(request.TransactionId)}/captures", config);
        using var httpRequest = CreateHttpRequest(HttpMethod.Get, uri, config.ApiKey);
        using var response = await SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return PaymentCaptureLookup.Unknown;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("_embedded", out var embedded) ||
            !embedded.TryGetProperty("captures", out var list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var captures = list.Deserialize<List<MollieCaptureResponse>>(MollieJsonOptions.Default)!
            .Where(capture => !string.Equals(capture.Status, "failed", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var amount = captures.Sum(capture => ParseMollieAmount(capture.Amount?.Value) ?? 0m);
        if (captures.Count > 0 && amount <= 0m)
        {
            return PaymentCaptureLookup.Unknown;
        }

        return captures.Count == 0
            ? PaymentCaptureLookup.Nothing
            : PaymentCaptureLookup.Captured(
                amount,
                captures[^1].Id,
                captures.Any(capture => string.Equals(capture.Status, "pending", StringComparison.OrdinalIgnoreCase)));
    }

    /// <remarks>https://docs.mollie.com/reference/release-authorization</remarks>
    public async Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return false;
        }

        var body = IsOAuthOrOrgAccessToken(config.ApiKey) && config.IsTestMode ? "{\"testmode\":true}" : "{}";
        using var httpRequest = CreateHttpRequest(
            HttpMethod.Post,
            $"payments/{Uri.EscapeDataString(request.TransactionId)}/release-authorization",
            config.ApiKey,
            body,
            idempotencyKey: Guid.NewGuid().ToString());
        using var response = await SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.NoContent)
        {
            return true;
        }

        // Without multiple captures Mollie has released the rest itself, and the payment is paid
        var (payment, _, _, _) = await FetchPaymentAsync(request.TransactionId, config, cancellationToken);
        return string.Equals(payment?.Status, "paid", StringComparison.OrdinalIgnoreCase);
    }
}
