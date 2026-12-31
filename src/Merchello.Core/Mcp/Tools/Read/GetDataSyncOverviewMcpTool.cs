using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncOverviewMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_overview";
    public string Description => "Gets store migration / DataSync overview including active sessions, recent runs, and entity counts. Shipping and review runs are not part of the answer.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["fileName", "inputFileName", "outputFileName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var overview = await dataSyncService.GetOverviewAsync(ct);
        var canReadCustomers = McpCustomerDetails.CanRead(context);
        var canReadOrders = context.Auth.HasScope(McpScopes.OrdersRead) &&
                            context.Auth.HasPermission(MerchelloPermissions.Orders.Read);

        bool IsAuthorizedEntityType(DataSyncEntityType entityType) => entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => true,
            DataSyncEntityType.Customers => canReadCustomers,
            DataSyncEntityType.Orders => canReadOrders,
            _ => false
        };

        var withheld = new List<string>();
        if (!canReadCustomers)
        {
            withheld.Add($"Customer counts and runs are left out: this needs the scope '{McpScopes.CustomersRead}' and the permission '{MerchelloPermissions.Customers.Read}'.");
        }

        if (!canReadOrders)
        {
            withheld.Add($"Order counts and runs are left out: this needs the scope '{McpScopes.OrdersRead}' and the permission '{MerchelloPermissions.Orders.Read}'.");
        }

        // A number that the caller may not see is left empty: a zero would say that there are none.
        return McpToolResult.Ok(new
        {
            overview.ProductRootCount,
            overview.VariantCount,
            overview.WarehouseCount,
            CustomerCount = canReadCustomers ? overview.CustomerCount : (int?)null,
            CustomerAddressCount = canReadCustomers ? overview.CustomerAddressCount : (int?)null,
            TotalInvoiceCount = canReadOrders ? overview.TotalInvoiceCount : (int?)null,
            ImportedInvoiceCount = canReadOrders ? overview.ImportedInvoiceCount : (int?)null,
            overview.StoreCurrencyCode,
            overview.InvoiceNumberPrefix,
            overview.IsSimpleMode,
            overview.DefaultWarehouseId,
            ActiveRun = overview.ActiveRun != null && IsAuthorizedEntityType(overview.ActiveRun.EntityType)
                ? overview.ActiveRun
                : null,
            RecentRuns = overview.RecentRuns.Where(r => IsAuthorizedEntityType(r.EntityType)).ToList(),
            overview.Adapters,
            withheld = withheld.Count == 0 ? null : string.Join(" ", withheld)
        });
    }
}
