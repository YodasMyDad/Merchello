using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Ganss.Xss;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Shared.Helpers;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Strict allowlist HTML sanitizer and safe URL resolver for merchant-editable email copy.
/// </summary>
public partial class EmailContentSanitizer : IEmailContentSanitizer
{
    [GeneratedRegex(@"\{\{([a-zA-Z0-9_.]+)(?:\s*\|\s*([^}]+))?\}\}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HrefAttributeRegex();

    [GeneratedRegex(@"<\s*(?:p|div|h[1-4]|ul|ol|li|blockquote|table|hr)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BlockHtmlRegex();

    [GeneratedRegex(@"</?\s*mj-[a-z0-9-]+(?:\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MjmlTagRegex();

    private static readonly string[] AllowedTags =
    [
        "p", "br", "strong", "b", "em", "i", "u", "s", "del",
        "h1", "h2", "h3", "h4",
        "ul", "ol", "li", "blockquote", "a", "hr", "span", "div"
    ];

    private static readonly string[] AllowedAttributes =
    [
        "href", "title", "style"
    ];

    private static readonly string[] AllowedCssProperties =
    [
        "color", "text-align", "font-weight", "font-style", "text-decoration"
    ];

    private static readonly string[] AllowedSchemes =
    [
        "http", "https", "mailto"
    ];

    public string SanitizeHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        // Strip any raw MJML tags first so an unclosed <mj-*> tag cannot swallow subsequent valid HTML nodes
        var withoutMjml = MjmlTagRegex().Replace(html, string.Empty);
        var sanitizer = CreateSanitizer();
        return sanitizer.Sanitize(withoutMjml);
    }

    public string RenderAndSanitizeBodyHtml(
        string? bodyTemplate,
        Func<string, string?> resolveToken,
        string? fallbackWebsiteUrl = null)
    {
        if (string.IsNullOrWhiteSpace(bodyTemplate))
        {
            return string.Empty;
        }

        // Convert plain multi-line text (no block HTML tags) into clean paragraphs before token resolution
        var normalized = BlockHtmlRegex().IsMatch(bodyTemplate)
            ? bodyTemplate
            : ConvertPlainTextToHtml(bodyTemplate);

        // Step 1: Resolve tokens inside href="..." attributes first with strict URL scheme validation
        var withSafeHrefs = HrefAttributeRegex().Replace(normalized, match =>
        {
            var rawHref = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(rawHref))
            {
                return string.Empty;
            }

            var resolvedHref = TokenRegex().Replace(rawHref, tokenMatch => ResolveTokenRaw(tokenMatch, resolveToken));
            if (TokenRegex().IsMatch(resolvedHref))
            {
                return string.Empty;
            }

            var safeUrl = ResolveSafeUrl(resolvedHref, fallbackWebsiteUrl, allowMailto: true);
            if (string.IsNullOrEmpty(safeUrl))
            {
                return string.Empty;
            }

            return $"href=\"{WebUtility.HtmlEncode(safeUrl)}\"";
        });

        // Step 2: Resolve all remaining {{token}} placeholders with HTML encoding so untrusted customer data cannot inject markup
        var withResolvedTokens = TokenRegex().Replace(withSafeHrefs, tokenMatch =>
        {
            var path = tokenMatch.Groups[1].Value;
            var fallbackGroup = tokenMatch.Groups[2];
            var value = resolveToken(path);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return WebUtility.HtmlEncode(value);
            }

            if (fallbackGroup.Success)
            {
                return WebUtility.HtmlEncode(fallbackGroup.Value.Trim());
            }

            return value != null ? WebUtility.HtmlEncode(value) : tokenMatch.Value;
        });

        // Step 3: Enforce strict email-safe HTML allowlist (blocks <script>, on*, <mj-*>, javascript:, etc.)
        return SanitizeHtml(withResolvedTokens);
    }

    public string? ResolveSafeUrl(string? url, string? fallbackWebsiteUrl = null, bool allowMailto = false)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\0') || trimmed.Contains('\r') || trimmed.Contains('\n'))
        {
            return null;
        }

        // Reject protocol-relative URLs ("//evil.example")
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        if (allowMailto && trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            var address = trimmed["mailto:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(address) || !address.Contains('@') || address.Contains('<') || address.Contains('>'))
            {
                return null;
            }

            return $"mailto:{address}";
        }

        // Root-relative paths resolved against the store website URL
        if (trimmed.StartsWith('/'))
        {
            if (string.IsNullOrWhiteSpace(fallbackWebsiteUrl))
            {
                return null;
            }

            var combined = trimmed.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
                ? StoreUrlHelper.TryBuildOriginRootUrl(fallbackWebsiteUrl, trimmed)
                : StoreUrlHelper.TryBuildStorefrontUrl(fallbackWebsiteUrl, trimmed);

            return Uri.TryCreate(combined, UriKind.Absolute, out var combinedUri) &&
                   combinedUri.Scheme is "http" or "https"
                ? combinedUri.AbsoluteUri
                : null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.Scheme is "http" or "https" ? absoluteUri.AbsoluteUri : null;
        }

        return null;
    }

    private static string ResolveTokenRaw(Match match, Func<string, string?> resolveToken)
    {
        var path = match.Groups[1].Value;
        var fallbackGroup = match.Groups[2];
        var value = resolveToken(path);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        if (fallbackGroup.Success)
        {
            return fallbackGroup.Value.Trim();
        }

        return value ?? match.Value;
    }

    private static string ConvertPlainTextToHtml(string plainText)
    {
        var normalized = plainText.Replace("\r\n", "\n").Replace('\r', '\n');
        var paragraphs = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var paragraph in paragraphs)
        {
            var trimmed = paragraph.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            sb.Append("<p>");
            sb.Append(trimmed.Replace("\n", "<br/>"));
            sb.Append("</p>");
        }

        return sb.ToString();
    }

    private static HtmlSanitizer CreateSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in AllowedTags)
        {
            sanitizer.AllowedTags.Add(tag);
        }

        sanitizer.AllowedAttributes.Clear();
        foreach (var attr in AllowedAttributes)
        {
            sanitizer.AllowedAttributes.Add(attr);
        }

        sanitizer.AllowedCssProperties.Clear();
        foreach (var prop in AllowedCssProperties)
        {
            sanitizer.AllowedCssProperties.Add(prop);
        }

        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in AllowedSchemes)
        {
            sanitizer.AllowedSchemes.Add(scheme);
        }

        sanitizer.AllowDataAttributes = false;
        sanitizer.KeepChildNodes = false;
        return sanitizer;
    }
}
