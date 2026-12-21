using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.AI.Security;

/// <summary>
/// Authorizes AI tool execution against the current backoffice user's Merchello section
/// and granular domain permissions.
/// </summary>
public interface IMerchelloAIToolAuthorizer
{
    /// <summary>
    /// Returns <see langword="true"/> when the current authenticated backoffice user has access
    /// to the Merchello backoffice section.
    /// </summary>
    bool CanAccessMerchello();

    /// <summary>
    /// Returns <see langword="true"/> when the current authenticated backoffice user has access
    /// to the Merchello section and holds the specified granular permission verb
    /// (e.g., <c>Merchello.Catalog.Read</c>).
    /// </summary>
    bool HasPermission(string permission) => CanAccessMerchello();

    /// <summary>
    /// Returns the authenticated backoffice user's key and display/username when available.
    /// </summary>
    (Guid? UserKey, string? UserName) GetCurrentUser() => (null, null);

    /// <summary>
    /// Returns the authenticated backoffice <see cref="IUser"/> when available.
    /// </summary>
    IUser? GetCurrentBackOfficeUser() => null;

    /// <summary>
    /// Returns <see langword="true"/> when the current authenticated backoffice user is an Umbraco Administrator.
    /// </summary>
    bool IsAdministrator() => false;

    /// <summary>
    /// Evaluates whether the current authenticated backoffice user has access to a specific Merchello store.
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task<bool> HasStoreAccessAsync(Guid storeId, CancellationToken cancellationToken = default) =>
        Task.FromResult(CanAccessMerchello());

    /// <summary>
    /// Evaluates whether the current authenticated backoffice user may mutate global cross-store resources
    /// (Administrator, single-store install, or access to all active stores).
    /// </summary>
    Task<bool> CanMutateGlobalResourceAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(IsAdministrator());
}
