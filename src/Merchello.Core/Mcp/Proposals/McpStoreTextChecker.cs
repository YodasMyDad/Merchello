using System.Net.Mail;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Texts that the settings service refuses when it saves. The assistant hears it when staging, before a person approves.
/// Every method returns what is wrong, or <see langword="null"/>. No value is fine too.
/// </summary>
internal static partial class McpStoreTextChecker
{
    public static string? FindEmailProblem(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        (IsOneLine(value) && MailAddress.TryCreate(value, out var address) &&
         string.Equals(address.Address, value, StringComparison.OrdinalIgnoreCase))
            ? null
            : $"{name} must be a valid email address.";

    public static string? FindUrlProblem(string name, string? value, bool allowPath = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var isPath = allowPath && value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal) &&
            !value.StartsWith("/\\", StringComparison.Ordinal);
        var isWebAddress = Uri.TryCreate(value, UriKind.Absolute, out var url) &&
            (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
        return IsOneLine(value) && (isPath || isWebAddress)
            ? null
            : $"{name} must be a full HTTP or HTTPS address{(allowPath ? ", or a path that starts with /" : string.Empty)}.";
    }

    public static string? FindColorProblem(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) || HexColorPattern().IsMatch(value)
            ? null
            : $"{name} must be a hex colour, such as #007bff.";

    public static string? FindFontProblem(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) || FontFamilyPattern().IsMatch(value)
            ? null
            : $"{name} can only have letters, digits, spaces, commas, hyphens and single quotes.";

    public static string? FindLineProblem(string name, string? value) =>
        value == null || IsOneLine(value) ? null : $"{name} must be one line.";

    private static bool IsOneLine(string value) => value.AsSpan().IndexOfAny('\r', '\n') < 0;

    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})\z")]
    private static partial Regex HexColorPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9\s,'-]+\z")]
    private static partial Regex FontFamilyPattern();
}
