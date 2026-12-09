using System.Reflection;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Security;

namespace Merchello.Automate.Security;

/// <summary>
/// Gates Umbraco Automate trigger dispatch for Merchello triggers against the Workspace Service Account's
/// Merchello section access, any declared <see cref="MerchelloRequiredPermissionAttribute"/>,
/// and store-level RBAC when the trigger output carries a <see cref="MerchelloTriggerOutputBase.StoreId"/>.
/// </summary>
public sealed class MerchelloTriggerDispatchAuthorizer(
    IMerchelloAutomateAuthorizer authorizer) : ITriggerDispatchAuthorizer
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

        if (context.TypedOutput is MerchelloTriggerOutputBase { StoreId: { } storeId } && storeId != Guid.Empty)
        {
            var storeResult = await authorizer.AuthorizeStoreAccessAsync(
                context.ServiceAccount,
                storeId,
                cancellationToken);
            if (!storeResult.Authorized)
            {
                return storeResult;
            }
        }

        return result;
    }
}
