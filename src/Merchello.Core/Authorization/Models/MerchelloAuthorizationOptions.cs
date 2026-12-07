namespace Merchello.Core.Authorization.Models;

/// <summary>
/// Infrastructure authorization configuration bound from <c>Merchello:Authorization</c>.
/// </summary>
public class MerchelloAuthorizationOptions
{
    /// <summary>
    /// Controls whether granular permissions are enforced, audited only, or bypassed in legacy section-only mode.
    /// Default: <see cref="MerchelloAuthorizationEnforcementMode.Enforce"/>.
    /// </summary>
    public MerchelloAuthorizationEnforcementMode EnforcementMode { get; set; } = MerchelloAuthorizationEnforcementMode.Enforce;

    /// <summary>
    /// When <see langword="true"/> (default), members of Umbraco's built-in Administrators group
    /// who have access to <c>Merchello.Section</c> are implicitly granted all Merchello permissions
    /// and an unlimited refund cap.
    /// </summary>
    public bool AdministratorsBypassGranularPermissions { get; set; } = true;
}
