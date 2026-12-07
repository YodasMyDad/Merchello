namespace Merchello.Core.Authorization.Models;

/// <summary>
/// Controls how Merchello enforces granular role-based permissions.
/// </summary>
public enum MerchelloAuthorizationEnforcementMode
{
    /// <summary>
    /// Enforces granular permissions and refund caps, returning HTTP 403 when missing (default).
    /// Existing user groups are backfilled once on upgrade so no users lose access unexpectedly.
    /// </summary>
    Enforce = 0,

    /// <summary>
    /// Logs missing granular permissions and refund cap violations as warnings without blocking requests.
    /// Useful for large enterprise rollouts to audit real usage before switching to <see cref="Enforce"/>.
    /// </summary>
    AuditOnly = 1,

    /// <summary>
    /// Reverts to legacy section-only authorization (<c>SectionAccessMerchello</c>),
    /// granting all Merchello capabilities and unlimited refunds to any user with Merchello section access.
    /// </summary>
    LegacySectionOnly = 2
}
