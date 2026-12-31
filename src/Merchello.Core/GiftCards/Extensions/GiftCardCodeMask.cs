using System.Text;

namespace Merchello.Core.GiftCards.Extensions;

/// <summary>
/// How much of a gift card code may be shown to somebody who does not hold the card.
/// </summary>
public static class GiftCardCodeMask
{
    /// <summary>
    /// The last four characters of a shorter code would give most of it away.
    /// </summary>
    internal const int MinSecretLength = 8;

    /// <summary>
    /// <c>****-1234</c>, or <c>****</c> for a short code.
    /// </summary>
    public static string Mask(string? code)
    {
        var secret = SplitPrefix(code).Secret;
        return secret.Length >= MinSecretLength ? $"****-{secret[^4..]}" : "****";
    }

    /// <summary>
    /// The same with the prefix that tells what kind of card it is, such as <c>GC-****-1234</c>.
    /// </summary>
    internal static string MaskWithPrefix(string? code) => SplitPrefix(code).Prefix + Mask(code);

    /// <summary>
    /// Whether the number printed on a card gives its code away. It is often the same in groups, with spaces or dashes,
    /// or without the prefix, and there can be other text around it, so only letters and digits count.
    /// </summary>
    public static bool IsSameSecret(string? printedNumber, string? code)
    {
        var printed = Simplify(printedNumber);
        var secret = Simplify(SplitPrefix(code).Secret);
        if (printed.Length == 0 || secret.Length == 0 || printed.Contains(secret, StringComparison.Ordinal))
        {
            return printed.Length > 0 && secret.Length > 0;
        }

        // A longer prefix is no secret either. This many characters give most of a code away.
        var dash = code!.IndexOf('-');
        var rest = dash > 0 && code[..dash].Trim().All(char.IsAsciiLetter) ? Simplify(code[(dash + 1)..]) : secret;
        var compared = rest.Length >= MinSecretLength ? rest : secret;
        return Enumerable.Range(0, Math.Max(0, compared.Length - MinSecretLength + 1))
            .Any(start => printed.Contains(compared.Substring(start, MinSecretLength), StringComparison.Ordinal));

        static string Simplify(string? text) =>
            string.Concat((text ?? string.Empty).Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
    }

    private static (string Prefix, string Secret) SplitPrefix(string? code)
    {
        var trimmed = code?.Trim() ?? string.Empty;
        var dash = trimmed.IndexOf('-');
        return dash is 2 or 3 && trimmed[..dash].All(char.IsAsciiLetter)
            ? (trimmed[..(dash + 1)], trimmed[(dash + 1)..])
            : (string.Empty, trimmed);
    }
}
