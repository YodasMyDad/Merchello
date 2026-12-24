using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Composers;

/// <summary>
/// Permissions that a later version added, and the user groups that get them, once.
/// </summary>
/// <param name="Name">For the log.</param>
/// <param name="Key">Remembers in the key-value store that it ran, so what an administrator takes away stays away.</param>
internal sealed record MerchelloPermissionBackfill(
    string Name,
    string Key,
    IReadOnlyList<string> Permissions,
    Func<IUserGroup, bool> IsNeededFor)
{
    public const string PendingSuffix = ".Pending";

    /// <summary>Remembers the groups that could not be saved.</summary>
    public string PendingKey => Key + PendingSuffix;
}
