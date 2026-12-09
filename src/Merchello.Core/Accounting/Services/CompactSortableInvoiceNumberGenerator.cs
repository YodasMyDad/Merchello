using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Optional compact lexicographically sortable invoice number generator (ULID-compatible 10-char 48-bit Crockford Base32 timestamp + CSPRNG suffix).
/// Prevents sequential order-volume enumeration while remaining sortable by creation time through year 10889.
/// </summary>
public partial class CompactSortableInvoiceNumberGenerator : IInvoiceNumberGenerator
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    [GeneratedRegex(@"\{Seq(?::[A-Za-z0-9]+)?\}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SeqTokenRegex();

    /// <inheritdoc />
    public string FormatNumber(InvoiceNumberGenerationContext context)
    {
        var utcNow = context.UtcNow == default ? DateTime.UtcNow : context.UtcNow;
        var timestampMs = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var encodedTime = EncodeBase32(timestampMs, 10);
        var randomSuffix = GenerateRandomChars(4);
        var compactId = $"{encodedTime}{randomSuffix}";

        var prefix = context.Prefix ?? string.Empty;
        if (string.IsNullOrWhiteSpace(context.Template))
        {
            return $"{prefix}{compactId}";
        }

        var storeKey = string.IsNullOrWhiteSpace(context.StoreKey)
            ? "DEFAULT"
            : context.StoreKey.Trim().ToUpperInvariant();

        var rendered = context.Template.Trim()
            .Replace("{Prefix}", prefix, StringComparison.OrdinalIgnoreCase)
            .Replace("{Year}", utcNow.Year.ToString("D4"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Month}", utcNow.Month.ToString("D2"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Day}", utcNow.Day.ToString("D2"), StringComparison.OrdinalIgnoreCase)
            .Replace("{StoreKey}", storeKey, StringComparison.OrdinalIgnoreCase);

        if (SeqTokenRegex().IsMatch(rendered))
        {
            return SeqTokenRegex().Replace(rendered, compactId);
        }

        return $"{rendered}{compactId}";
    }

    /// <inheritdoc />
    public Task<string> GenerateNextAsync(
        MerchelloDbContext db,
        InvoiceNumberGenerationContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(FormatNumber(context));

    private static string EncodeBase32(long value, int length)
    {
        Span<char> buffer = stackalloc char[length];
        var remaining = Math.Max(0L, value);
        for (var i = length - 1; i >= 0; i--)
        {
            buffer[i] = Alphabet[(int)(remaining & 31)];
            remaining >>= 5;
        }

        return new string(buffer);
    }

    private static string GenerateRandomChars(int length)
    {
        Span<byte> bytes = stackalloc byte[length];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = Alphabet[bytes[i] & 31];
        }

        return new string(chars);
    }
}
