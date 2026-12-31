using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// The link with which a buyer opens an agent's checkout on the shop's own checkout page (<c>continue_url</c>).
/// The session ID is protected, because session IDs can be guessed and the page shows the buyer's details.
/// </summary>
public static class UcpCheckoutLink
{
    /// <summary>The route of the link, below the path of the store.</summary>
    public const string Path = "/ucp/checkout/";

    private const string Purpose = "Merchello.Ucp.CheckoutLink.v1";

    /// <summary>
    /// The path of the link for a session, valid until <paramref name="expiresAt"/>.
    /// </summary>
    public static string CreatePath(IDataProtectionProvider dataProtection, Guid sessionId, DateTimeOffset expiresAt) =>
        Path + CreateProtector(dataProtection).Protect(sessionId.ToString("N"), expiresAt);

    /// <summary>
    /// The session of a link, or null when the link is not valid (any more).
    /// </summary>
    public static Guid? ReadSessionId(IDataProtectionProvider dataProtection, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            return Guid.TryParse(CreateProtector(dataProtection).Unprotect(token), out var sessionId) ? sessionId : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static ITimeLimitedDataProtector CreateProtector(IDataProtectionProvider dataProtection) =>
        dataProtection.CreateProtector(Purpose).ToTimeLimitedDataProtector();
}
