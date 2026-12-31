using Merchello.Core.Mcp.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace Merchello.Tests.AI;

internal static class CopilotStagingPolicyTestExtensions
{
    /// <summary>
    /// Registers the settings that decide whether Copilot may stage changes. The store's own MCP server is off.
    /// </summary>
    public static IServiceCollection AddCopilotStagingPolicy(this IServiceCollection services, bool allowCopilotWriteProposals)
    {
        var options = new Mock<IOptionsMonitor<McpOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = true,
            AllowCopilotWriteProposals = allowCopilotWriteProposals
        });
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings());

        services.AddSingleton(options.Object);
        services.AddScoped(_ => settings.Object);
        return services;
    }
}
