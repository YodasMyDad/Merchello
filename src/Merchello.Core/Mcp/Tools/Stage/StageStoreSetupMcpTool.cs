using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageStoreSetupMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_store_setup";

    public string Description =>
        "Stages an initial store setup proposal (store name, mode simple|advanced, currency, country, tax group/rate, shipping taxability, initial warehouse/location, shipping regions & flat-rate options, optional sample data) for human review and APPLY SETUP confirmation in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["storeName","storeCurrencyCode","defaultShippingCountry"],"properties":{"storeMode":{"type":"string","enum":["simple","advanced"]},"storeName":{"type":"string"},"storeEmail":{"type":["string","null"]},"storePhone":{"type":["string","null"]},"storeWebsiteUrl":{"type":"string"},"storeAddress":{"type":"string"},"storeCurrencyCode":{"type":"string","description":"3-letter ISO currency code (e.g. USD, GBP, EUR)."},"defaultShippingCountry":{"type":"string","description":"2-letter ISO country code (e.g. US, GB, DE)."},"displayPricesIncTax":{"type":"boolean"},"configureTax":{"type":"boolean","default":true},"taxGroupName":{"type":"string","default":"Standard Tax"},"taxRate":{"type":"number","minimum":0,"maximum":100,"default":0,"description":"Rate of the tax group that is created when the store has none. At most 4 decimals, for example 8.875."},"isShippingTaxable":{"type":"boolean"},"warehouseName":{"type":"string","description":"The warehouse and shipping values are used only when the store has no warehouse."},"warehouseCode":{"type":"string"},"supplierName":{"type":"string"},"shipFromAddressOne":{"type":"string"},"shipFromTownCity":{"type":"string"},"shipFromRegionCode":{"type":"string"},"shipFromPostalCode":{"type":"string"},"shipFromCountryCode":{"type":"string"},"shippingRegionMode":{"type":"string","enum":["domestic","worldwide","custom"],"default":"domestic"},"shippingCountryCodes":{"type":"array","items":{"type":"string"}},"shippingOptions":{"type":"array","items":{"type":"object","required":["name","cost"],"properties":{"name":{"type":"string"},"cost":{"type":"number","minimum":0},"daysFrom":{"type":"integer","default":3},"daysTo":{"type":"integer","default":5},"isNextDay":{"type":"boolean","default":false}}}},"installSampleData":{"type":"boolean","default":false},"installStarterKit":{"type":"boolean","default":false}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.StoreSetup, context, arguments, ct);
}
