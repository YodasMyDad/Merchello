namespace Merchello.Core.Email.Services.Interfaces;

/// <summary>
/// Sanitizes merchant-authored rich-text email HTML and validates email URLs
/// to prevent XSS, script execution, and MJML markup breakout.
/// </summary>
public interface IEmailContentSanitizer
{
    /// <summary>
    /// Sanitizes an HTML fragment using a strict email-safe allowlist.
    /// Strips scripts, event handlers, unsafe URI schemes, and MJML tags.
    /// </summary>
    string SanitizeHtml(string? html);

    /// <summary>
    /// Resolves safe token placeholders inside an email body template (validating anchor href URLs
    /// and HTML-encoding interpolated values) and sanitizes the resulting HTML.
    /// </summary>
    string RenderAndSanitizeBodyHtml(
        string? bodyTemplate,
        Func<string, string?> resolveToken,
        string? fallbackWebsiteUrl = null);

    /// <summary>
    /// Validates and resolves an email link or image URL to an absolute safe URL
    /// (http/https, plus optional mailto:). Returns null for unsafe or relative URLs without a base URL.
    /// </summary>
    string? ResolveSafeUrl(string? url, string? fallbackWebsiteUrl = null, bool allowMailto = false);
}
