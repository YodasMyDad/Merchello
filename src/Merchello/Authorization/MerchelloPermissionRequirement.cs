using Microsoft.AspNetCore.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Authorization requirement verifying access to <c>Merchello.Section</c> plus one or more
/// Merchello granular permission verbs.
/// </summary>
public sealed class MerchelloPermissionRequirement : IAuthorizationRequirement
{
    public MerchelloPermissionRequirement(IReadOnlyList<string> requiredPermissions, bool requireAll = false)
    {
        if (requiredPermissions == null || requiredPermissions.Count == 0)
        {
            throw new ArgumentException("At least one required permission must be specified.", nameof(requiredPermissions));
        }

        RequiredPermissions = requiredPermissions;
        RequireAll = requireAll;
    }

    public MerchelloPermissionRequirement(string requiredPermission)
        : this([requiredPermission], requireAll: true)
    {
    }

    /// <summary>
    /// Permission verb(s) checked against the authenticated user's Umbraco User Groups.
    /// </summary>
    public IReadOnlyList<string> RequiredPermissions { get; }

    /// <summary>
    /// When <see langword="true"/>, the user must hold every verb in <see cref="RequiredPermissions"/> (AND).
    /// When <see langword="false"/>, any single verb satisfies the requirement (OR).
    /// </summary>
    public bool RequireAll { get; }
}
