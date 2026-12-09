using Merchello.Core.Authorization.Models;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Security;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Automate.Security;

/// <summary>
/// Evaluates Umbraco Automate Workspace Service Accounts against Merchello section access,
/// granular <c>Merchello.*</c> permissions, host financial-mutation settings, and store-currency refund caps.
/// </summary>
public interface IMerchelloAutomateAuthorizer
{
    /// <summary>
    /// Resolves the Workspace's Service Account <see cref="IUser"/> from the active <see cref="ActionContext"/>.
    /// </summary>
    Task<IUser?> ResolveServiceAccountAsync(ActionContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that the Service Account associated with <paramref name="context"/> has Merchello section access
    /// and all listed granular <paramref name="permissions"/>.
    /// </summary>
    Task<AutomationAuthorizationResult> AuthorizeActionAsync(
        ActionContext context,
        IReadOnlyList<string> permissions,
        bool requiresFinancialMutation = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that <paramref name="serviceAccount"/> has Merchello section access and all listed
    /// granular <paramref name="permissions"/> for trigger dispatch.
    /// </summary>
    AutomationAuthorizationResult AuthorizeServiceAccount(
        IUser? serviceAccount,
        IReadOnlyList<string> permissions);

    /// <summary>
    /// Evaluates a payment refund against the Service Account's configured store-currency refund cap
    /// and per-invoice anti-split limits via <see cref="Merchello.Core.Authorization.Services.Interfaces.IRefundAuthorizationService"/>.
    /// </summary>
    Task<RefundAuthorizationDecision> AuthorizeRefundAsync(
        ActionContext context,
        Guid paymentId,
        decimal? requestedAmount,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that <paramref name="serviceAccount"/> has per-store access to <paramref name="storeId"/> (Multi-Store P3).
    /// Default interface implementation preserves backward compatibility for existing mocks.
    /// </summary>
    Task<AutomationAuthorizationResult> AuthorizeStoreAccessAsync(
        IUser? serviceAccount,
        Guid storeId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AutomationAuthorizationResult.Success);
}
