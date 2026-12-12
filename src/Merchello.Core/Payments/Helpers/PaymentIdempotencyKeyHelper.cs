using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.Payments.Helpers;

/// <summary>
/// Bounds payment/refund idempotency keys deterministically so neither SQL Server column limits
/// nor external payment gateway idempotency headers ever truncate or reject long composite keys.
/// </summary>
public static class PaymentIdempotencyKeyHelper
{
    /// <summary>
    /// Safe upper bound compatible with SQL Server <c>nvarchar(256)</c> and external gateway headers.
    /// Keys longer than this limit are deterministically SHA-256 hashed to a 71-char token.
    /// </summary>
    public const int MaxNormalizedLength = 128;

    public static string? Normalize(string? idempotencyKey, int maxLength = MaxNormalizedLength)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return null;
        }

        var trimmed = idempotencyKey.Trim();
        var effectiveMax = Math.Max(71, maxLength);
        if (trimmed.Length <= effectiveMax)
        {
            return trimmed;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed))).ToLowerInvariant();
        return $"sha256:{hash}";
    }
}
