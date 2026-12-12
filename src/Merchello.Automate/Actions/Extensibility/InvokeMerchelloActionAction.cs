using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using AutomateActionContext = Umbraco.Automate.Core.Actions.ActionContext;
using AutomateActionResult = Umbraco.Automate.Core.Actions.ActionResult;
using MerchelloActionContext = Merchello.Core.Actions.Models.ActionContext;

namespace Merchello.Automate.Actions.Extensibility;

[Action(
    MerchelloAutomateConstants.ActionAliases.InvokeMerchelloAction,
    "Invoke Merchello Action",
    Description = "Executes any registered ServerSide IMerchelloAction plugin and enforces its granular Merchello permission.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-bolt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission]
public sealed class InvokeMerchelloActionAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IMerchelloAutomateAuthorizer authorizer)
    : MerchelloActionBase<InvokeMerchelloActionActionSettings, InvokeMerchelloActionActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<AutomateActionResult> ExecuteAsync(
        AutomateActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<InvokeMerchelloActionActionSettings>();
        var actionKey = settings.ActionKey?.Trim();
        if (string.IsNullOrWhiteSpace(actionKey))
        {
            return FailValidation("Merchello Action Key is required.");
        }

        if (!TryParseOptionalGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var invErr))
        {
            return invErr!;
        }

        if (!TryParseOptionalGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var ordErr))
        {
            return ordErr!;
        }

        if (!TryParseOptionalGuid(settings.ProductRootId, nameof(settings.ProductRootId), out var productRootId, out var prErr))
        {
            return prErr!;
        }

        if (!TryParseOptionalGuid(settings.ProductId, nameof(settings.ProductId), out var productId, out var prodErr))
        {
            return prodErr!;
        }

        if (!TryParseOptionalGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var custErr))
        {
            return custErr!;
        }

        if (!TryParseOptionalGuid(settings.WarehouseId, nameof(settings.WarehouseId), out var warehouseId, out var whErr))
        {
            return whErr!;
        }

        if (!TryParseOptionalGuid(settings.SupplierId, nameof(settings.SupplierId), out var supplierId, out var supErr))
        {
            return supErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IActionResolver>();

        var merchelloAction = resolver.GetAction(actionKey);
        if (merchelloAction is null)
        {
            return FailValidation($"Merchello action '{actionKey}' was not found.");
        }

        if (merchelloAction.Metadata.Behavior != ActionBehavior.ServerSide)
        {
            return FailValidation(
                $"Merchello action '{actionKey}' has behavior '{merchelloAction.Metadata.Behavior}'; only ServerSide actions can be invoked from workflows.");
        }

        var requiredPermission = !string.IsNullOrWhiteSpace(merchelloAction.Metadata.RequiredPermission)
            ? merchelloAction.Metadata.RequiredPermission
            : ResolveDefaultPermission(merchelloAction.Metadata.Category);

        var auth = await authorizer.AuthorizeActionAsync(
            context,
            [requiredPermission],
            requiresFinancialMutation: false,
            cancellationToken);

        if (!auth.Authorized)
        {
            var reason = auth.FailureReason ?? $"Service Account lacks permission '{requiredPermission}' required by action '{actionKey}'.";
            context.LogError(reason);
            return FailAuth(reason);
        }

        var actionContext = new MerchelloActionContext
        {
            Category = merchelloAction.Metadata.Category,
            InvoiceId = invoiceId,
            OrderId = orderId,
            ProductRootId = productRootId,
            ProductId = productId,
            CustomerId = customerId,
            WarehouseId = warehouseId,
            SupplierId = supplierId
        };

        async Task<AutomateActionResult> ExecuteScopedAsync()
        {
            if (await ValidateStoreWarehouseAndProductAccessAsync(
                scope.ServiceProvider,
                warehouseId,
                productRootId,
                productId,
                cancellationToken) is { } accessDenied)
            {
                return accessDenied;
            }

            // Defense-in-depth: validate BOTH invoiceId and orderId independently against the active store scope
            // so combining StoreId/InvoiceId with a cross-store or legacy Default-Store entity cannot bypass store isolation.
            var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
            if (storeContext is not null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty)
            {
                var invoiceService = scope.ServiceProvider.GetService<IInvoiceService>();
                if (invoiceId.HasValue && invoiceService is not null)
                {
                    var invoice = await invoiceService.GetInvoiceAsync(invoiceId.Value, cancellationToken);
                    if (invoice is not null && !invoice.StoreId.MatchesStoreScope(storeContext))
                    {
                        var reason = $"Invoice '{invoiceId.Value}' does not belong to the active store.";
                        context.LogError(reason);
                        return FailAuth(reason);
                    }
                }

                if (orderId.HasValue && invoiceService is not null)
                {
                    var order = await invoiceService.GetOrderWithDetailsAsync(orderId.Value, cancellationToken);
                    var owningStoreId = order?.StoreId ?? order?.Invoice?.StoreId;
                    if (order is not null && !owningStoreId.MatchesStoreScope(storeContext))
                    {
                        var reason = $"Order '{orderId.Value}' does not belong to the active store.";
                        context.LogError(reason);
                        return FailAuth(reason);
                    }
                }
            }

            var result = await merchelloAction.ExecuteAsync(actionContext, cancellationToken);
            if (!result.Success)
            {
                var message = result.Message ?? $"Merchello action '{actionKey}' failed.";
                context.LogError(message);
                return FailOperation(message);
            }

            context.LogInfo($"Executed Merchello action '{actionKey}' ({merchelloAction.Metadata.DisplayName}): {result.Message ?? "OK"}.");
            return Success(new InvokeMerchelloActionActionOutput
            {
                ActionKey = merchelloAction.Metadata.Key,
                DisplayName = merchelloAction.Metadata.DisplayName,
                Succeeded = true,
                Message = result.Message
            });
        }

        if (!string.IsNullOrWhiteSpace(settings.StoreId))
        {
            return await RunInOptionalStoreScopeAsync(
                scope.ServiceProvider,
                settings.StoreId,
                ExecuteScopedAsync,
                cancellationToken,
                context,
                authorizer);
        }

        if (invoiceId.HasValue)
        {
            return await RunInInvoiceStoreScopeAsync(
                scope.ServiceProvider,
                context,
                invoiceId.Value,
                ExecuteScopedAsync,
                cancellationToken,
                authorizer);
        }

        if (orderId.HasValue)
        {
            return await RunInOrderStoreScopeAsync(
                scope.ServiceProvider,
                context,
                orderId.Value,
                ExecuteScopedAsync,
                cancellationToken,
                authorizer);
        }

        return await RunInOptionalStoreScopeAsync(
            scope.ServiceProvider,
            storeIdOrKey: null,
            ExecuteScopedAsync,
            cancellationToken,
            context,
            authorizer);
    }

    private static string ResolveDefaultPermission(ActionCategory category) =>
        category switch
        {
            ActionCategory.Customer => MerchelloPermissions.Customers.Write,
            ActionCategory.Order => MerchelloPermissions.Orders.Write,
            ActionCategory.Product => MerchelloPermissions.Catalog.Write,
            ActionCategory.Warehouse => MerchelloPermissions.Settings.Write,
            ActionCategory.Supplier => MerchelloPermissions.Settings.Write,
            _ => MerchelloPermissions.Settings.Write
        };
}
