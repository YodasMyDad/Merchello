using Merchello.Automate.Configuration;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Security;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;

namespace Merchello.Automate.Security;

/// <summary>
/// Default <see cref="IMerchelloAutomateAuthorizer"/> implementation.
/// Safe to register as a singleton because all scoped Merchello services are resolved per invocation
/// through <see cref="IServiceScopeFactory"/>.
/// </summary>
public sealed class MerchelloAutomateAuthorizer(
    IServiceScopeFactory serviceScopeFactory,
    IOptionsMonitor<MerchelloAutomateOptions> optionsMonitor,
    IWorkspaceServiceAccountResolver? workspaceServiceAccountResolver = null,
    IUserService? userService = null) : IMerchelloAutomateAuthorizer
{
    public async Task<IUser?> ResolveServiceAccountAsync(
        ActionContext context,
        CancellationToken cancellationToken = default)
    {
        var executionContext = context.ExecutionContext;
        if (executionContext is null)
        {
            return null;
        }

        if (workspaceServiceAccountResolver is not null && executionContext.WorkspaceId != Guid.Empty)
        {
            var resolved = await workspaceServiceAccountResolver.GetServiceAccountAsync(
                executionContext.WorkspaceId,
                cancellationToken);
            if (resolved is not null)
            {
                return IsActiveServiceAccount(resolved) ? resolved : null;
            }
        }

        if (userService is not null && executionContext.ServiceAccountKey != Guid.Empty)
        {
            var fallback = await userService.GetAsync(executionContext.ServiceAccountKey);
            return fallback is not null && IsActiveServiceAccount(fallback) ? fallback : null;
        }

        return null;
    }

    private static bool IsActiveServiceAccount(IUser serviceAccount) =>
        serviceAccount.IsApproved && !serviceAccount.IsLockedOut;

    public async Task<AutomationAuthorizationResult> AuthorizeActionAsync(
        ActionContext context,
        IReadOnlyList<string> permissions,
        bool requiresFinancialMutation = false,
        CancellationToken cancellationToken = default)
    {
        var options = optionsMonitor.CurrentValue;

        if (requiresFinancialMutation && !options.AllowFinancialMutations)
        {
            return AutomationAuthorizationResult.Fail(
                $"Action '{context.ActionAlias}' moves funds through a payment gateway and is disabled by default. " +
                $"Set '{MerchelloAutomateOptions.SectionName}:AllowFinancialMutations' to true in appsettings.json to opt in.");
        }

        var serviceAccount = await ResolveServiceAccountAsync(context, cancellationToken);
        return AuthorizeServiceAccount(serviceAccount, permissions);
    }

    public AutomationAuthorizationResult AuthorizeServiceAccount(
        IUser? serviceAccount,
        IReadOnlyList<string> permissions)
    {
        if (serviceAccount is null)
        {
            return AutomationAuthorizationResult.Fail(
                "No Umbraco Automate Workspace Service Account could be resolved for this run.");
        }

        if (!IsActiveServiceAccount(serviceAccount))
        {
            return AutomationAuthorizationResult.Fail(
                $"Workspace Service Account '{serviceAccount.Username}' is disabled or locked out.");
        }

        using var scope = serviceScopeFactory.CreateScope();
        var evaluator = scope.ServiceProvider.GetService<IMerchelloPermissionEvaluator>();

        if (evaluator is null)
        {
            if (!serviceAccount.AllowedSections.Contains(
                    Merchello.Core.Constants.Sections.Merchello,
                    StringComparer.OrdinalIgnoreCase))
            {
                return AutomationAuthorizationResult.Fail(
                    $"Workspace Service Account '{serviceAccount.Username}' does not have access to the Merchello section.");
            }

            return AutomationAuthorizationResult.Success;
        }

        if (!evaluator.HasSectionAccess(serviceAccount))
        {
            return AutomationAuthorizationResult.Fail(
                $"Workspace Service Account '{serviceAccount.Username}' does not have access to the '{Merchello.Core.Constants.Sections.Merchello}' section.");
        }

        if (permissions.Count == 0)
        {
            return AutomationAuthorizationResult.Success;
        }

        var missing = permissions
            .Where(p => !string.IsNullOrWhiteSpace(p) && !evaluator.HasPermission(serviceAccount, p))
            .ToList();

        if (missing.Count > 0)
        {
            return AutomationAuthorizationResult.Fail(
                $"Workspace Service Account '{serviceAccount.Username}' lacks required Merchello permission(s): {string.Join(", ", missing)}.");
        }

        return AutomationAuthorizationResult.Success;
    }

    public async Task<RefundAuthorizationDecision> AuthorizeRefundAsync(
        ActionContext context,
        Guid paymentId,
        decimal? requestedAmount,
        CancellationToken cancellationToken = default)
    {
        var options = optionsMonitor.CurrentValue;
        if (!options.AllowFinancialMutations)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason =
                    $"Automated refunds are disabled by default. Set '{MerchelloAutomateOptions.SectionName}:AllowFinancialMutations' to true in appsettings.json to opt in.",
                EffectiveCap = EffectiveRefundCap.Denied
            };
        }

        var serviceAccount = await ResolveServiceAccountAsync(context, cancellationToken);
        if (serviceAccount is null)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = "No Umbraco Automate Workspace Service Account could be resolved for refund authorization.",
                EffectiveCap = EffectiveRefundCap.Denied
            };
        }

        var sectionAndVerbResult = AuthorizeServiceAccount(serviceAccount, [MerchelloPermissions.Payments.Refund]);
        if (!sectionAndVerbResult.Authorized)
        {
            return new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = sectionAndVerbResult.FailureReason,
                EffectiveCap = EffectiveRefundCap.Denied
            };
        }

        using var scope = serviceScopeFactory.CreateScope();
        var refundAuthorizationService = scope.ServiceProvider.GetRequiredService<IRefundAuthorizationService>();
        return await refundAuthorizationService.AuthorizeRefundAsync(
            new AuthorizeRefundParameters
            {
                User = serviceAccount,
                PaymentId = paymentId,
                RequestedAmount = requestedAmount
            },
            cancellationToken);
    }

    public async Task<AutomationAuthorizationResult> AuthorizeStoreAccessAsync(
        IUser? serviceAccount,
        Guid storeId,
        CancellationToken cancellationToken = default)
    {
        if (serviceAccount is null)
        {
            return AutomationAuthorizationResult.Fail(
                "No Umbraco Automate Workspace Service Account could be resolved for store authorization.");
        }

        if (!IsActiveServiceAccount(serviceAccount))
        {
            return AutomationAuthorizationResult.Fail(
                $"Workspace Service Account '{serviceAccount.Username}' is disabled or locked out.");
        }

        using var scope = serviceScopeFactory.CreateScope();
        var evaluator = scope.ServiceProvider.GetService<IMerchelloPermissionEvaluator>();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
        if (evaluator is null || multiStoreService is null)
        {
            return AutomationAuthorizationResult.Success;
        }

        var store = storeId != Guid.Empty
            ? await multiStoreService.GetStoreByIdAsync(storeId, cancellationToken)
            : await multiStoreService.GetDefaultStoreAsync(cancellationToken);
        if (store is null)
        {
            return storeId != Guid.Empty
                ? AutomationAuthorizationResult.Fail($"Merchello store '{storeId}' was not found.")
                : AutomationAuthorizationResult.Fail("Unable to resolve default Merchello store for authorization.");
        }

        if (!store.IsActive)
        {
            return AutomationAuthorizationResult.Fail(
                $"Merchello store '{store.DisplayName}' ({store.StoreKey}) is inactive.");
        }

        if (!evaluator.HasStoreAccess(serviceAccount, store))
        {
            return AutomationAuthorizationResult.Fail(
                $"Workspace Service Account '{serviceAccount.Username}' does not have access to store '{store.DisplayName}' ({store.StoreKey}).");
        }

        return AutomationAuthorizationResult.Success;
    }
}
