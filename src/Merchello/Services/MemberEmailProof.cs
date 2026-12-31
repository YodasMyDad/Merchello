using System.Security.Claims;
using Merchello.Core.Customers.Services;
using Microsoft.AspNetCore.Identity;
using Umbraco.Cms.Core.Security;

namespace Merchello.Services;

/// <summary>
/// Says when a member account proves that an email address belongs to the person who signed in.
/// </summary>
internal static class MemberEmailProof
{
    private static readonly string StampClaimType = new ClaimsIdentityOptions().SecurityStampClaimType;

    /// <summary>
    /// True when the member has this address and used a link that was sent to it. Umbraco ends the other sessions of a
    /// member some time after a password reset, not at once. A session from before the reset may be the one of whoever
    /// registered somebody else's address, so it proves nothing.
    /// </summary>
    /// <param name="member">The member, as stored now.</param>
    /// <param name="email">The address to prove.</param>
    /// <param name="principal">Who makes this request, if anybody.</param>
    public static bool HasConfirmed(this MemberIdentityUser? member, string? email, ClaimsPrincipal? principal) =>
        member is { EmailConfirmed: true } &&
        EmailAddressMatch.IsSame(member.Email, email) &&
        !IsOlderSession(member, principal);

    private static bool IsOlderSession(MemberIdentityUser member, ClaimsPrincipal? principal)
    {
        // A backoffice user has another kind of identity, with a stamp of its own.
        var stamp = principal?.Identities
            .Where(i => i.AuthenticationType == IdentityConstants.ApplicationScheme)
            .Select(i => i.FindFirst(StampClaimType)?.Value)
            .FirstOrDefault(s => !string.IsNullOrEmpty(s));

        return stamp != null && !string.Equals(stamp, member.SecurityStamp, StringComparison.Ordinal);
    }
}
