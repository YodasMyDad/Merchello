using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Merchello.AI.Tools;

/// <summary>
/// What the Copilot tools that stage a change have in common.
/// </summary>
internal static class MerchelloAIStagingHelper
{
    // A value the assistant did not give is left out, because null asks to clear the field.
    private static readonly JsonSerializerOptions ArgumentOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions OutputOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// The same rule as for proposals. Tools that stage through <c>IMcpProposalService</c> get it there; a tool that
    /// stages in another way must ask here.
    /// </summary>
    internal static async Task<bool> IsStagingAllowedAsync(IServiceProvider scopedServices, CancellationToken cancellationToken)
    {
        var options = scopedServices.GetRequiredService<IOptionsMonitor<McpOptions>>().CurrentValue;
        var settings = await scopedServices.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync(cancellationToken);
        return McpProposalService.IsWriteProposalAllowed(options, settings, "copilot");
    }

    /// <param name="args">The values that were given, without the store key: the store is already resolved.</param>
    internal static JsonElement ToArguments<T>(T args) => JsonSerializer.SerializeToElement(args, ArgumentOptions);

    internal static object FormatStagedResult(McpProposalDetailDto proposal, string baseUrl)
    {
        var node = JsonSerializer.SerializeToNode(McpStageToolHelper.FormatStagedResult(proposal, baseUrl).Data, OutputOptions)!;
        McpUntrustedWrapper.WrapJsonKeys(node, McpStageToolHelper.UntrustedOutputKeys);
        return node;
    }
}
