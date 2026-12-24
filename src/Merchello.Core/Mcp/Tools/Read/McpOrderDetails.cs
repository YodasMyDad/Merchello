using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

/// <summary>
/// Decides whether a tool that asks for the permission for customers may also show how many orders they have.
/// </summary>
internal static class McpOrderDetails
{
    private const string Withheld =
        "The number of orders is left out: this needs the orders:read scope and the permission to view orders.";

    public static bool CanRead(AuthenticatedMcpContext auth) =>
        auth.HasScope(McpScopes.OrdersRead) &&
        auth.HasPermission(MerchelloPermissions.Orders.Read);

    /// <summary>
    /// Tells the assistant that the number is missing on purpose, so that it does not report a customer without orders.
    /// </summary>
    public static string? GetWithheldNote(bool canReadOrders) => canReadOrders ? null : Withheld;
}
