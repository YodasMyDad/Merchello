using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageTaxSetupMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_tax_setup";

    public string Description =>
        "Stages creation or updates of tax groups, regional tax rates, shipping tax overrides, and non-sensitive manual tax provider settings for human review and APPLY TAX confirmation in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"taxGroups":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string","description":"Existing tax group ID. A group is also found by its name."},"name":{"type":"string"},"taxPercentage":{"type":"number","minimum":0,"maximum":100,"description":"At most 4 decimals, for example 8.875."},"rates":{"type":"array","items":{"type":"object","required":["countryCode","taxPercentage"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"taxPercentage":{"type":"number","minimum":0,"maximum":100,"description":"At most 4 decimals, for example 8.875."}}},"description":"Rates to add or change. Rates you do not list stay as they are."}}}},"shippingTaxOverrides":{"type":"array","items":{"type":"object","required":["countryCode"],"properties":{"countryCode":{"type":"string"},"regionCode":{"type":"string"},"shippingTaxGroupId":{"type":["string","null"],"description":"null means shipping to this destination is never taxed."},"shippingTaxGroupName":{"type":"string"}}}},"manualProviderSettings":{"type":"object","properties":{"activateManualProvider":{"type":"boolean"},"isShippingTaxable":{"type":"boolean"},"shippingTaxGroupId":{"type":["string","null"]},"shippingTaxGroupName":{"type":"string"}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (HasManualProviderSettings(arguments) &&
            (!context.Auth.HasScope(McpScopes.ProvidersStage) ||
             !context.Auth.HasPermission(MerchelloPermissions.Providers.Manage)))
        {
            return Task.FromResult(McpToolResult.Error(
                "forbidden",
                "Modifying tax provider activation or settings via manualProviderSettings requires 'providers:stage' scope and 'Merchello.Providers.Manage' permission."));
        }

        return McpStageToolHelper.StageAsync(proposalService, McpActionKind.TaxSetup, context, arguments, ct);
    }

    private static bool HasManualProviderSettings(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in arguments.EnumerateObject())
        {
            if (string.Equals(prop.Name, "manualProviderSettings", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return true;
            }
        }

        return false;
    }
}
