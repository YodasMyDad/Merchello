using System.Text.Json;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Scans and redacts secret credentials and high-entropy API tokens before data enters or leaves MCP.
/// Never corrupts valid JSON structure when redacting string contents.
/// </summary>
public static partial class McpOutputFilter
{
    public const string RedactedPlaceholder = "[REDACTED]";

    private static readonly string[] SensitiveKeyFragments =
    [
        "secret",
        "apikey",
        "api_key",
        "api-key",
        "password",
        "passwd",
        "passphrase",
        "privatekey",
        "private_key",
        "private-key",
        "clientsecret",
        "client_secret",
        "client-secret",
        "webhooksecret",
        "webhook_secret",
        "webhook-secret",
        "signingsecret",
        "signing_secret",
        "signing-secret",
        "accesstoken",
        "access_token",
        "access-token",
        "refreshtoken",
        "refresh_token",
        "refresh-token",
        "bearer",
        "connectionstring",
        "connection_string",
        "protectedextendeddata",
        "protected_extended_data",
        "downloadtoken",
        "download_token",
        "hmac",
        "noncehash",
        "nonce_hash",
        "keyhash",
        "key_hash",
        "keysalt",
        "key_salt",
        "unsubscribenonce",
        "unsubscribe_nonce"
    ];

    /// <summary>
    /// Returns <see langword="true"/> if a JSON property name indicates a secret credential field.
    /// </summary>
    public static bool IsSensitiveKeyName(string? keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        var normalized = keyName.Trim();
        foreach (var fragment in SensitiveKeyFragments)
        {
            if (normalized.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Recursively inspects a JSON payload for sensitive property key names (e.g. <c>secretKey</c>,
    /// <c>apiKey</c>, <c>webhookSecret</c>, <c>password</c>) OR recognized secret token values.
    /// </summary>
    public static bool ContainsSensitiveKeyOrSecret(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (IsSensitiveKeyName(prop.Name))
                    {
                        return true;
                    }

                    if (ContainsSensitiveKeyOrSecret(prop.Value))
                    {
                        return true;
                    }
                }
                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsSensitiveKeyOrSecret(item))
                    {
                        return true;
                    }
                }
                return false;

            case JsonValueKind.String:
                return ContainsSecretPattern(element.GetString());

            default:
                return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="input"/> contains any recognized secret or token pattern.
    /// Used as an input guard on <c>stage_*</c> tools (especially <c>stage_provider_handoff</c>).
    /// </summary>
    public static bool ContainsSecretPattern(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        return PemPrivateKeyRegex().IsMatch(input)
            || StripeSecretRegex().IsMatch(input)
            || MerchelloTokenRegex().IsMatch(input)
            || AwsAccessKeyRegex().IsMatch(input)
            || PayPalSecretTokenRegex().IsMatch(input)
            || GitHubTokenRegex().IsMatch(input)
            || SlackTokenRegex().IsMatch(input)
            || JwtRegex().IsMatch(input)
            || BearerTokenRegex().IsMatch(input)
            || ConnectionStringPasswordRegex().IsMatch(input);
    }

    /// <summary>
    /// Redacts all recognized secret patterns from <paramref name="input"/>.
    /// </summary>
    public static string RedactSecrets(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        var result = input;
        result = PemPrivateKeyRegex().Replace(result, RedactedPlaceholder);
        result = StripeSecretRegex().Replace(result, RedactedPlaceholder);
        result = MerchelloTokenRegex().Replace(result, RedactedPlaceholder);
        result = AwsAccessKeyRegex().Replace(result, RedactedPlaceholder);
        result = PayPalSecretTokenRegex().Replace(result, RedactedPlaceholder);
        result = GitHubTokenRegex().Replace(result, RedactedPlaceholder);
        result = SlackTokenRegex().Replace(result, RedactedPlaceholder);
        result = JwtRegex().Replace(result, RedactedPlaceholder);
        result = BearerTokenRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = ConnectionStringPasswordRegex().Replace(result, $"$1{RedactedPlaceholder}");
        result = SensitiveJsonPropertyRegex().Replace(result, $"$1\"{RedactedPlaceholder}\"");
        return result;
    }

    [GeneratedRegex(
        @"(""(?:[^""]*(?:secret|api[_-]?key|password|passwd|passphrase|private[_-]?key|access[_-]?token|refresh[_-]?token|protected[_]?extended[_]?data|download[_]?token|hmac|nonce[_-]?hash|key[_-]?hash|key[_-]?salt|unsubscribe[_-]?nonce)[^""]*)""\s*:\s*)""(?!\*{8}"")(?:\\.|[^""\\])*""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveJsonPropertyRegex();

    [GeneratedRegex(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----(?:\\n|[\s\S])*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(
        @"\b(?:sk_live|sk_test|rk_live|rk_test|whsec)_[A-Za-z0-9]{10,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex StripeSecretRegex();

    [GeneratedRegex(
        @"\b(?:mch_live|mch_mcp|mch_rt|mch_code|mch_cs|mk_[a-z]+)_[A-Za-z0-9_-]{8,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex MerchelloTokenRegex();

    [GeneratedRegex(
        @"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(
        @"(?:\bA21AA[A-Za-z0-9_-]{20,}\b|access_token\$(?:sandbox|production)\$[A-Za-z0-9]{10,})",
        RegexOptions.CultureInvariant)]
    private static partial Regex PayPalSecretTokenRegex();

    [GeneratedRegex(
        @"\b(?:ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(
        @"\bxox[baprs]-[A-Za-z0-9-]{10,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(
        @"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        @"(\bBearer\s+)[A-Za-z0-9\-._~+/]{16,}=*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        @"(\b(?:Password|Pwd)\s*=\s*)(?!\[REDACTED\])[^;""'\r\n\s,}]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringPasswordRegex();
}
