using Merchello.Core.Actions.Interfaces;
using Merchello.Core.Actions.Models;
using Merchello.Core.Authorization;

namespace Merchello.ActionExamples.Actions;

public class OrderServerSideAuditAction : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "merchello-examples.order-server-side-audit",
        DisplayName = "Run Order Audit (Server-Side)",
        Category = ActionCategory.Order,
        Behavior = ActionBehavior.ServerSide,
        Icon = "icon-check",
        Description = "Example server-side order action demonstrating Backoffice button and Umbraco Automate invocation.",
        RequiredPermission = MerchelloPermissions.Orders.Write,
        SortOrder = 300
    };

    public Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken = default)
    {
        var target = context.OrderId?.ToString() ?? context.InvoiceId?.ToString() ?? "unspecified target";
        return Task.FromResult(ActionResult.Ok($"Order server-side audit completed for {target}."));
    }
}
