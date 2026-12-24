using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

/// <summary>
/// Decides whether a tool that asks for another permission, such as the one for orders, may also show who the customer is.
/// </summary>
internal static class McpCustomerDetails
{
    private const string Withheld =
        "Customer names are left out and cannot be searched: this needs the customers:read scope and the permission to view customers.";

    public static bool CanRead(McpToolExecutionContext context) => CanRead(context.Auth);

    public static bool CanRead(AuthenticatedMcpContext auth) =>
        auth.HasScope(McpScopes.CustomersRead) &&
        auth.HasPermission(MerchelloPermissions.Customers.Read);

    /// <summary>
    /// Tells the assistant that details are missing on purpose, so that it does not report a customer without a name.
    /// </summary>
    public static string? GetWithheldNote(bool canReadCustomers) => canReadCustomers ? null : Withheld;
}
