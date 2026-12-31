using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// Signs ShipBob webhook messages the documented way: HMAC-SHA256 over <c>{id}.{timestamp}.{body}</c>, keyed with the
/// base64-decoded part of the secret after <c>whsec_</c>. See https://developer.shipbob.com/2026-01/webhooks.
/// </summary>
internal static class ShipBobWebhookSignature
{
    private const string SecretPrefix = "whsec_";

    /// <summary>
    /// The keys a saved secret can stand for, the documented one first. Earlier versions used the saved text itself as
    /// the key, so a store that saved the secret in another form to make that work must keep working.
    /// </summary>
    public static IReadOnlyList<byte[]> GetKeys(string secret)
    {
        var text = secret.Trim();
        var encoded = text.StartsWith(SecretPrefix, StringComparison.Ordinal) ? text[SecretPrefix.Length..] : text;
        var savedText = Encoding.UTF8.GetBytes(secret);
        return DecodeBase64(encoded) is { Length: > 0 } key ? [key, savedText] : [savedText];
    }

    public static byte[] Compute(string messageId, string timestamp, string body, byte[] key) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{messageId}.{timestamp}.{body}"));

    /// <summary>
    /// Decodes base64 with or without its padding: the example signature in ShipBob's documentation has none.
    /// </summary>
    public static byte[]? DecodeBase64(string value)
    {
        var text = value.Trim().TrimEnd('=');
        try
        {
            return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
