using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncOverviewMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_overview";
    public string Description => "Gets store migration / DataSync overview including active sessions, recent runs, and entity counts.";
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
        var canReadCustomers = context.Auth.HasScope(McpScopes.CustomersRead) &&
                               context.Auth.HasPermission(MerchelloPermissions.Customers.Read);
        var canReadOrders = context.Auth.HasScope(McpScopes.OrdersRead) &&
                            context.Auth.HasPermission(MerchelloPermissions.Orders.Read);

        bool IsAuthorizedEntityType(DataSyncEntityType entityType) => entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => true,
            DataSyncEntityType.Customers => canReadCustomers,
            DataSyncEntityType.Orders => canReadOrders,
            _ => false
        };

        var filtered = new DataSyncMigrationOverviewDto
        {
            ProductRootCount = overview.ProductRootCount,
            VariantCount = overview.VariantCount,
            WarehouseCount = overview.WarehouseCount,
            CustomerCount = canReadCustomers ? overview.CustomerCount : 0,
            CustomerAddressCount = canReadCustomers ? overview.CustomerAddressCount : 0,
            TotalInvoiceCount = canReadOrders ? overview.TotalInvoiceCount : 0,
            ImportedInvoiceCount = canReadOrders ? overview.ImportedInvoiceCount : 0,
            StoreCurrencyCode = overview.StoreCurrencyCode,
            InvoiceNumberPrefix = overview.InvoiceNumberPrefix,
            IsSimpleMode = overview.IsSimpleMode,
            DefaultWarehouseId = overview.DefaultWarehouseId,
            ActiveRun = overview.ActiveRun != null && IsAuthorizedEntityType(overview.ActiveRun.EntityType)
                ? overview.ActiveRun
                : null,
            RecentRuns = overview.RecentRuns.Where(r => IsAuthorizedEntityType(r.EntityType)).ToList(),
            Adapters = overview.Adapters
        };

        return McpToolResult.Ok(filtered);
    }
}
