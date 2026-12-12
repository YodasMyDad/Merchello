using System.Reflection;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Security;

namespace Merchello.Automate.Security;

/// <summary>
/// Gates Umbraco Automate trigger dispatch for Merchello triggers against the Workspace Service Account's
/// Merchello section access, any declared <see cref="MerchelloRequiredPermissionAttribute"/>,
/// and store-level RBAC against the trigger output's owning store (falling back to Default Store when null/empty).
/// </summary>
public sealed class MerchelloTriggerDispatchAuthorizer(
    IMerchelloAutomateAuthorizer authorizer,
    IServiceScopeFactory? serviceScopeFactory = null) : ITriggerDispatchAuthorizer
{
    public async Task<AutomationAuthorizationResult> AuthorizeAsync(
        TriggerDispatchAuthorizationContext context,
        CancellationToken cancellationToken)
    {
        var trigger = context.Trigger;
        if (trigger is null)
        {
            return AutomationAuthorizationResult.Success;
        }

        var isMerchelloTrigger =
            !string.IsNullOrWhiteSpace(trigger.Alias) &&
            trigger.Alias.StartsWith(MerchelloAutomateConstants.AliasPrefix, StringComparison.OrdinalIgnoreCase);

        var permissionAttribute = trigger.GetType().GetCustomAttribute<MerchelloRequiredPermissionAttribute>(inherit: true);
        if (!isMerchelloTrigger && permissionAttribute is null)
        {
            return AutomationAuthorizationResult.Success;
        }

        var result = authorizer.AuthorizeServiceAccount(
            context.ServiceAccount,
            permissionAttribute?.Permissions ?? []);

        if (!result.Authorized)
        {
            return result;
        }

        if (context.TypedOutput is MerchelloTriggerOutputBase output)
        {
            var effectiveStoreId = output.StoreId ?? Guid.Empty;
            if (effectiveStoreId == Guid.Empty && serviceScopeFactory is not null)
            {
                using var scope = serviceScopeFactory.CreateScope();
                var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
                if (multiStoreService is not null)
                {
                    var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                    if (defaultStore is null)
                    {
                        return AutomationAuthorizationResult.Fail(
                            "Unable to resolve default Merchello store for trigger authorization.");
                    }

                    effectiveStoreId = defaultStore.Id;
                }
            }

            var storeResult = await authorizer.AuthorizeStoreAccessAsync(
                context.ServiceAccount,
                effectiveStoreId,
                cancellationToken);
            if (!storeResult.Authorized)
            {
                return storeResult;
            }
        }

        return result;
    }
}
