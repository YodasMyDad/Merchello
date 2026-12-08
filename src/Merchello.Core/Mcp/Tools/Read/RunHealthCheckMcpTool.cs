using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class RunHealthCheckMcpTool(IHealthCheckService healthCheckService) : IMcpTool
{
    public string Name => "run_health_check";
    public string Description => "Executes a specific Merchello health check by alias and returns its status, summary, and affected item count.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["alias"],"properties":{"alias":{"type":"string","description":"Health check alias from list_health_checks."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["summary"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var alias = McpToolJsonHelper.GetOptionalString(arguments, "alias");
        if (string.IsNullOrWhiteSpace(alias))
        {
            return McpToolResult.Error("invalid_params", "alias is required.");
        }

        try
        {
            var result = await healthCheckService.RunCheckAsync(alias, ct);
            return McpToolResult.Ok(new
            {
                alias,
                status = result.Status.ToString().ToLowerInvariant(),
                summary = result.Summary,
                affectedCount = result.AffectedCount
            });
        }
        catch (KeyNotFoundException)
        {
            return McpToolResult.Error("not_found", $"Health check '{alias}' was not found.");
        }
    }
}
