using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Merchello.Services;

/// <summary>
/// Creates and validates Data Protection-signed, time-bound confirmation tokens stored in cookies
/// for order confirmation and post-purchase upsell authorization.
/// </summary>
public static class ConfirmationTokenHelper
{
    private const string ProtectorPurpose = "Merchello.ConfirmationToken.v1";
    private const string TokenPrefix = "ct1:";
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(24);

    public static string CreateToken(
        IDataProtectionProvider dataProtectionProvider,
        Guid invoiceId,
        TimeSpan? lifetime = null)
    {
        var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(lifetime ?? DefaultTokenLifetime).ToUnixTimeSeconds();
        var payload = $"{invoiceId:N}|{expiresAtUtc.ToString(CultureInfo.InvariantCulture)}";
        return TokenPrefix + protector.Protect(payload);
    }

    public static bool TryValidateToken(
        IDataProtectionProvider dataProtectionProvider,
        string? token,
        Guid expectedInvoiceId)
    {
        if (string.IsNullOrWhiteSpace(token) || expectedInvoiceId == Guid.Empty)
        {
            return false;
        }

        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
            var protectedPayload = token[TokenPrefix.Length..];
            var payload = protector.Unprotect(protectedPayload);
            var parts = payload.Split('|');
            if (parts.Length != 2)
            {
                return false;
            }

            if (!Guid.TryParseExact(parts[0], "N", out var tokenInvoiceId) &&
                !Guid.TryParse(parts[0], out tokenInvoiceId))
            {
                return false;
            }

            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expiresUnix))
            {
                return false;
            }

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresUnix)
            {
                return false;
            }

            return tokenInvoiceId == expectedInvoiceId;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
