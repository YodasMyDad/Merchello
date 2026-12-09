using Asp.Versioning;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Actions.Dtos;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ActionContext = Merchello.Core.Actions.Models.ActionContext;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ActionsApiController(
    IActionResolver actionResolver,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null,
    IInvoiceService? invoiceService = null,
    IStoreContext? storeContext = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Lists available actions for an optional category and/or behavior that the current user is authorized to run.
    /// </summary>
    [HttpGet("actions")]
    [ProducesResponseType<List<ActionDto>>(StatusCodes.Status200OK)]
    public IActionResult GetActions([FromQuery] string? category = null, [FromQuery] string? behavior = null)
    {
        IEnumerable<IMerchelloAction> actions;
        if (string.IsNullOrWhiteSpace(category))
        {
            actions = actionResolver.GetActions();
        }
        else if (Enum.TryParse<ActionCategory>(category, ignoreCase: true, out var actionCategory))
        {
            actions = actionResolver.GetActionsForCategory(actionCategory);
        }
        else
        {
            return BadRequest($"Invalid category: {category}");
        }

        if (!string.IsNullOrWhiteSpace(behavior))
        {
            if (!Enum.TryParse<ActionBehavior>(behavior, ignoreCase: true, out var actionBehavior))
            {
                return BadRequest($"Invalid behavior: {behavior}");
            }

            actions = actions.Where(a => a.Metadata.Behavior == actionBehavior);
        }

        var dtos = actions
            .Where(CanExecuteAction)
            .OrderBy(a => a.Metadata.Category.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Metadata.SortOrder)
            .ThenBy(a => a.Metadata.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(a => new ActionDto
            {
                Key = a.Metadata.Key,
                DisplayName = a.Metadata.DisplayName,
                Category = a.Metadata.Category.ToString(),
                Behavior = ToCamelCase(a.Metadata.Behavior.ToString()),
                Icon = a.Metadata.Icon,
                Description = a.Metadata.Description,
                SortOrder = a.Metadata.SortOrder,
                SidebarJsModule = a.Metadata.SidebarJsModule,
                SidebarElementTag = a.Metadata.SidebarElementTag,
                SidebarSize = a.Metadata.SidebarSize
            }).ToList();

        return Ok(dtos);
    }

    /// <summary>
    /// Executes a server-side action.
    /// </summary>
    [HttpPost("actions/execute")]
    [ProducesResponseType<ExecuteActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExecuteAction(
        [FromBody] ExecuteActionDto dto,
        CancellationToken cancellationToken)
    {
        var action = actionResolver.GetAction(dto.ActionKey);
        if (action == null)
        {
            return NotFound($"Action '{dto.ActionKey}' not found.");
        }

        if (!CanExecuteAction(action))
        {
            return Forbid();
        }

        if (action.Metadata.Behavior != ActionBehavior.ServerSide)
        {
            return BadRequest($"Action '{dto.ActionKey}' is not a server-side action.");
        }

        if (await EnsureEntityInStoreScopeAsync(dto, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var context = BuildContext(dto, action.Metadata.Category);
        var result = await action.ExecuteAsync(context, cancellationToken);

        return Ok(new ExecuteActionResultDto
        {
            Success = result.Success,
            Message = result.Message
        });
    }

    /// <summary>
    /// Executes a download action and returns the file.
    /// </summary>
    [HttpPost("actions/download")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadAction(
        [FromBody] ExecuteActionDto dto,
        CancellationToken cancellationToken)
    {
        var action = actionResolver.GetAction(dto.ActionKey);
        if (action == null)
        {
            return NotFound($"Action '{dto.ActionKey}' not found.");
        }

        if (!CanExecuteAction(action))
        {
            return Forbid();
        }

        if (action.Metadata.Behavior != ActionBehavior.Download)
        {
            return BadRequest($"Action '{dto.ActionKey}' is not a download action.");
        }

        if (await EnsureEntityInStoreScopeAsync(dto, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var context = BuildContext(dto, action.Metadata.Category);
        var result = await action.ExecuteAsync(context, cancellationToken);

        if (!result.Success || result.FileBytes == null)
        {
            return BadRequest(result.Message ?? "Download action failed.");
        }

        return File(
            result.FileBytes,
            result.ContentType ?? "application/octet-stream",
            result.FileName ?? "download");
    }

    private bool CanExecuteAction(IMerchelloAction action)
    {
        if (currentUserPermissionService == null)
        {
            return true;
        }

        var requiredPermission = !string.IsNullOrWhiteSpace(action.Metadata.RequiredPermission)
            ? action.Metadata.RequiredPermission
            : ResolveDefaultPermission(action.Metadata.Category, action.Metadata.Behavior);

        return currentUserPermissionService.HasPermission(requiredPermission);
    }

    private static string ResolveDefaultPermission(ActionCategory category, ActionBehavior behavior) =>
        (category, behavior) switch
        {
            (ActionCategory.Customer, ActionBehavior.Download) => MerchelloPermissions.Customers.Export,
            (ActionCategory.Customer, ActionBehavior.Sidebar) => MerchelloPermissions.Customers.Read,
            (ActionCategory.Customer, _) => MerchelloPermissions.Customers.Write,
            (ActionCategory.Order, ActionBehavior.Download) => MerchelloPermissions.Orders.Read,
            (ActionCategory.Order, ActionBehavior.Sidebar) => MerchelloPermissions.Orders.Read,
            (ActionCategory.Order, _) => MerchelloPermissions.Orders.Write,
            (ActionCategory.Product, ActionBehavior.Download) => MerchelloPermissions.Catalog.Read,
            (ActionCategory.Product, ActionBehavior.Sidebar) => MerchelloPermissions.Catalog.Read,
            (ActionCategory.Product, _) => MerchelloPermissions.Catalog.Write,
            (ActionCategory.Warehouse, ActionBehavior.Download or ActionBehavior.Sidebar) => MerchelloPermissions.Settings.Read,
            (ActionCategory.Warehouse, _) => MerchelloPermissions.Settings.Write,
            (ActionCategory.Supplier, ActionBehavior.Download or ActionBehavior.Sidebar) => MerchelloPermissions.Settings.Read,
            (ActionCategory.Supplier, _) => MerchelloPermissions.Settings.Write,
            _ => MerchelloPermissions.Settings.Write
        };

    private static ActionContext BuildContext(ExecuteActionDto dto, ActionCategory category) => new()
    {
        Category = category,
        InvoiceId = dto.InvoiceId,
        OrderId = dto.OrderId,
        ProductRootId = dto.ProductRootId,
        ProductId = dto.ProductId,
        CustomerId = dto.CustomerId,
        WarehouseId = dto.WarehouseId,
        SupplierId = dto.SupplierId,
        Data = dto.Data
    };

    private static string ToCamelCase(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToLowerInvariant(value[0]) + value[1..];

    private async Task<IActionResult?> EnsureEntityInStoreScopeAsync(
        ExecuteActionDto dto,
        CancellationToken cancellationToken)
    {
        if (storeContext == null ||
            storeContext.GetScopeFilter().IsUnrestrictedAllStores ||
            invoiceService == null)
        {
            return null;
        }

        if (dto.InvoiceId.HasValue && dto.InvoiceId.Value != Guid.Empty)
        {
            var invoice = await invoiceService.GetInvoiceAsync(dto.InvoiceId.Value, cancellationToken);
            if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
            {
                return NotFound("Invoice not found.");
            }
        }

        if (dto.OrderId.HasValue && dto.OrderId.Value != Guid.Empty)
        {
            var order = await invoiceService.GetOrderWithDetailsAsync(dto.OrderId.Value, cancellationToken);
            if (order == null)
            {
                return NotFound("Order not found.");
            }

            var invoice = order.Invoice;
            if (invoice == null && order.InvoiceId != Guid.Empty)
            {
                invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, cancellationToken);
            }

            if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
            {
                return NotFound("Order not found.");
            }
        }

        return null;
    }
}
