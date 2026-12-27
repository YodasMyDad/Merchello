using System.Net.Http;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Buckaroo;

public partial class BuckarooPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>
    /// Buckaroo takes no key. It refuses more than was authorized, and by default a second capture:
    /// https://docs.buckaroo.io/docs/creditcards-requests
    /// </remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || await GetStatusAsync(config, request.TransactionId, cancellationToken) is not { } original)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var amount = 0m;
        string? captureKey = null;
        var isPending = false;
        foreach (var related in ReadRelatedTransactions(original))
        {
            if (related.Type is not null &&
                (related.Type.Contains("refund", StringComparison.OrdinalIgnoreCase) ||
                 related.Type.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
                 related.Type.Contains("reversal", StringComparison.OrdinalIgnoreCase) ||
                 related.Type.Contains("storno", StringComparison.OrdinalIgnoreCase) ||
                 related.Type.Contains("chargeback", StringComparison.OrdinalIgnoreCase) ||
                 related.Type.Contains("reject", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Any other related transaction can be the capture, so an answer without it is not good enough
            if (await GetStatusAsync(config, related.Key, cancellationToken) is not { } capture)
            {
                return PaymentCaptureLookup.Unknown;
            }

            var statusCode = ExtractStatusCode(capture);
            if (IsRefusedCapture(statusCode))
            {
                continue;
            }

            if (statusCode is not (190 or >= 790 and <= 794) ||
                !capture.TryGetProperty("AmountDebit", out var debit) || debit.ValueKind != JsonValueKind.Number || debit.GetDecimal() <= 0m)
            {
                return PaymentCaptureLookup.Unknown;
            }

            amount += debit.GetDecimal();
            captureKey = related.Key;
            isPending |= statusCode != 190;
        }

        return captureKey is null
            ? PaymentCaptureLookup.Nothing
            : PaymentCaptureLookup.Captured(amount, captureKey, isPending, replacePaymentTransactionId: true);
    }

    /// <summary>Failed, rejected or cancelled. Pending is 790 to 794, and any other code does not say what happened.</summary>
    private static bool IsRefusedCapture(int statusCode) => statusCode is 490 or 491 or 492 or 690 or 890 or 891;

    private static IEnumerable<(string Key, string? Type)> ReadRelatedTransactions(JsonElement transaction) =>
        transaction.TryGetProperty("RelatedTransactions", out var related) && related.ValueKind == JsonValueKind.Array
            ? related.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("RelatedTransactionKey", out var key) &&
                    !string.IsNullOrWhiteSpace(key.GetString()))
                .Select(item => (
                    item.GetProperty("RelatedTransactionKey").GetString()!,
                    item.TryGetProperty("RelationType", out var type) ? type.GetString() : null))
                .ToList()
            : [];

    private async Task<JsonElement?> GetStatusAsync(BuckarooConfig config, string transactionKey, CancellationToken cancellationToken)
    {
        using var response = await SendSignedJsonAsync(
            config,
            HttpMethod.Get,
            $"Transaction/Status/{Uri.EscapeDataString(transactionKey)}",
            payload: null,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.Clone();
    }
}
