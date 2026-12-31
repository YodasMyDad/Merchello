using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetHealthCheckDetailsMcpTool(IHealthCheckService healthCheckService) : IMcpTool
{
    public string Name => "get_health_check_details";
    public string Description => "Returns paginated affected items for a specific Merchello health check alias.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["alias"],"properties":{"alias":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "description"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var alias = McpToolJsonHelper.GetOptionalString(arguments, "alias");
        if (string.IsNullOrWhiteSpace(alias))
        {
            return McpToolResult.Error("invalid_params", "alias is required.");
        }

        var page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000);
        var pageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50);

        try
        {
            var details = await healthCheckService.GetCheckDetailAsync(alias, page, pageSize, ct);
            return McpToolResult.Ok(details);
        }
        catch (KeyNotFoundException)
        {
            return McpToolResult.Error("not_found", $"Health check '{alias}' was not found.");
        }
    }
}
