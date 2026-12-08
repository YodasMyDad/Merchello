using System.Reflection;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;

namespace Merchello.Automate.Security;

/// <summary>
/// Enforces Merchello granular RBAC permissions (<see cref="MerchelloRequiredPermissionAttribute"/>)
/// and host financial-mutation opt-in across all Merchello actions executed by Umbraco Automate.
/// </summary>
public sealed class MerchelloAutomateAuthorizationMiddleware(
    IMerchelloAutomateAuthorizer authorizer) : IActionMiddleware
{
    public async Task<ActionResult> ApplyAsync(
        ActionContext context,
        ActionMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        var action = context.Action;
        if (action is null)
        {
            return await next(context, cancellationToken);
        }

        var isMerchelloAction =
            !string.IsNullOrWhiteSpace(context.ActionAlias) &&
            context.ActionAlias.StartsWith(MerchelloAutomateConstants.AliasPrefix, StringComparison.OrdinalIgnoreCase);

        var permissionAttribute = action.GetType().GetCustomAttribute<MerchelloRequiredPermissionAttribute>(inherit: true);
        if (!isMerchelloAction && permissionAttribute is null)
        {
            return await next(context, cancellationToken);
        }

        var requiredPermissions = permissionAttribute?.Permissions ?? [];
        var requiresFinancialMutation = permissionAttribute?.RequiresFinancialMutation ?? false;

        var authorization = await authorizer.AuthorizeActionAsync(
            context,
            requiredPermissions,
            requiresFinancialMutation,
            cancellationToken);

        if (!authorization.Authorized)
        {
            var reason = authorization.FailureReason ?? "Workspace Service Account is not authorized for this Merchello action.";
            context.LogError(reason);
            return ActionResult.Failed(
                new UnauthorizedAccessException(reason),
                StepRunErrorCategory.Authentication);
        }

        return await next(context, cancellationToken);
    }
}
