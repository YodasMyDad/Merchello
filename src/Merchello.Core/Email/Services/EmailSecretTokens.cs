using System.Text;
using System.Text.RegularExpressions;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Knows which email tokens give access or money (gift card codes, sign-in, download and payment links),
/// and keeps them out of the stored subject line.
/// </summary>
internal static partial class EmailSecretTokens
{
    public const string HiddenValue = "[hidden]";

    private const string SubjectMarkerStart = "<!--merchello-subject:";
    private const string SubjectMarkerEnd = "-->";

    // Matched against the last part of the token path.
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Gift cards
        "pin", "pinHash", "physicalCardNumber",
        // Sign-in, consent, reviews and unsubscribe
        "token", "tokenHash", "reminderTokenHash", "activationToken", "activationUrl", "confirmationToken", "confirmationUrl",
        "resetToken", "resetUrl", "submitUrl", "unsubscribeUrl", "unsubscribeLink",
        // Downloads, saved baskets and payments
        "downloadUrl", "downloadLinks", "recoveryLink", "paymentLinkToken", "paymentLinkUrl", "paymentLinkLandingUrl",
        "clientSecret", "redirectUrl", "challengeUrl", "challengeData", "settingsJson"
    };

    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_.]+)[^}]*\}\}")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    /// <summary>
    /// True when the value of this token can be used to spend, sign in, download or pay.
    /// </summary>
    public static bool IsSecret(string tokenPath)
    {
        var parts = tokenPath.Split('.');
        return SecretNames.Contains(parts[^1]) ||
               (parts.Length > 1 &&
                parts[^1].Equals("code", StringComparison.OrdinalIgnoreCase) &&
                parts[^2].Equals("giftCard", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Replaces every secret token in an expression with <see cref="HiddenValue"/>.
    /// </summary>
    public static string Hide(string expression) =>
        TokenPattern().Replace(expression, match => IsSecret(match.Groups[1].Value) ? HiddenValue : match.Value);

    /// <summary>
    /// Hides every link in a subject line that was stored readable. The address of the shop itself stays.
    /// </summary>
    public static string HideLinks(string subject) =>
        LinkPattern().Replace(subject, match =>
            Uri.TryCreate(match.Value, UriKind.Absolute, out var url) && url.PathAndQuery == "/" && url.Fragment.Length == 0
                ? match.Value
                : HiddenValue);

    /// <summary>
    /// Puts the real subject in front of a body that is about to be encrypted.
    /// </summary>
    public static string AddSubject(string subject, string body) =>
        $"{SubjectMarkerStart}{Convert.ToBase64String(Encoding.UTF8.GetBytes(subject))}{SubjectMarkerEnd}{body}";

    public static bool CarriesSubject(string body) => body.StartsWith(SubjectMarkerStart, StringComparison.Ordinal);

    /// <summary>
    /// Takes the real subject back out of a decrypted body. Returns the stored subject when the body carries none.
    /// </summary>
    public static (string? Subject, string Body) TakeSubject(string? storedSubject, string body)
    {
        if (!CarriesSubject(body))
        {
            return (storedSubject, body);
        }

        var end = body.IndexOf(SubjectMarkerEnd, StringComparison.Ordinal);
        var subject = Encoding.UTF8.GetString(Convert.FromBase64String(body[SubjectMarkerStart.Length..end]));
        return (subject, body[(end + SubjectMarkerEnd.Length)..]);
    }
}
