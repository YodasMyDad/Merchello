using System.Reflection;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Dispatch.Authorization;
using Umbraco.Automate.Core.Security;

namespace Merchello.Automate.Security;

/// <summary>
/// Gates Umbraco Automate trigger dispatch for Merchello triggers against the Workspace Service Account's
/// Merchello section access and any declared <see cref="MerchelloRequiredPermissionAttribute"/>.
/// </summary>
public sealed class MerchelloTriggerDispatchAuthorizer(
    IMerchelloAutomateAuthorizer authorizer) : ITriggerDispatchAuthorizer
{
    public Task<AutomationAuthorizationResult> AuthorizeAsync(
        TriggerDispatchAuthorizationContext context,
        CancellationToken cancellationToken)
    {
        var trigger = context.Trigger;
        if (trigger is null)
        {
            return Task.FromResult(AutomationAuthorizationResult.Success);
        }

        var isMerchelloTrigger =
            !string.IsNullOrWhiteSpace(trigger.Alias) &&
            trigger.Alias.StartsWith(MerchelloAutomateConstants.AliasPrefix, StringComparison.OrdinalIgnoreCase);

        var permissionAttribute = trigger.GetType().GetCustomAttribute<MerchelloRequiredPermissionAttribute>(inherit: true);
        if (!isMerchelloTrigger && permissionAttribute is null)
        {
            return Task.FromResult(AutomationAuthorizationResult.Success);
        }

        var result = authorizer.AuthorizeServiceAccount(
            context.ServiceAccount,
            permissionAttribute?.Permissions ?? []);

        return Task.FromResult(result);
    }
}
