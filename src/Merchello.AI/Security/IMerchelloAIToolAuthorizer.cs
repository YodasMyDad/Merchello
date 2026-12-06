namespace Merchello.AI.Security;

/// <summary>
/// Authorizes AI tool execution against the current backoffice user's Merchello section permissions.
/// </summary>
public interface IMerchelloAIToolAuthorizer
{
    /// <summary>
    /// Returns <see langword="true"/> when the current authenticated backoffice user has access
    /// to the Merchello backoffice section.
    /// </summary>
    bool CanAccessMerchello();
}
