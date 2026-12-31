using System.Reflection;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.AI;

/// <summary>
/// Every Copilot tool that stages something obeys <see cref="McpOptions.AllowCopilotWriteProposals"/>, and passes on only
/// what the assistant mentioned.
/// </summary>
public class CopilotStagingSwitchTests
{
    private static readonly Dictionary<Type, object> Arguments = new()
    {
        [typeof(StageStoreSetupTool)] = new StageStoreSetupArgs("Shop", "GBP", "GB"),
        [typeof(StageProviderHandoffTool)] = new StageProviderHandoffArgs("payment", "stripe"),
        [typeof(StageProductImportTool)] = new StageProductImportArgs(CsvText: "Handle,Title\nmug,Mug")
    };

    [Fact]
    public async Task WithTheSwitchOff_NoStagingToolStagesAnything()
    {
        // A tool that is added later has to be added to this test
        var stagingTools = typeof(StageProductImportTool).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<AIToolAttribute>()?.ScopeId.EndsWith("stage", StringComparison.OrdinalIgnoreCase) == true ||
                        (t.GetCustomAttribute<AIToolAttribute>() != null && t.Name.StartsWith("Stage", StringComparison.Ordinal)));
        stagingTools.ShouldBe(Arguments.Keys, ignoreOrder: true);

        var dataSync = new Mock<IDataSyncService>(MockBehavior.Strict);
        var database = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>(MockBehavior.Strict);
        var services = Services();
        services.AddCopilotStagingPolicy(allowCopilotWriteProposals: false);
        services.AddScoped(_ => dataSync.Object);
        services.AddScoped<IMcpProposalService>(sp => new McpProposalService(
            database.Object,
            new McpActionProposalFactory(),
            [],
            sp.GetRequiredService<IMerchelloStoreSettingsService>(),
            Mock.Of<IMerchelloPermissionEvaluator>(),
            Mock.Of<IMcpAuditService>(),
            sp.GetRequiredService<IOptionsMonitor<McpOptions>>(),
            NullLogger<McpProposalService>.Instance));
        await using var provider = services.BuildServiceProvider();

        foreach (var (type, arguments) in Arguments)
        {
            var result = JsonSerializer.Serialize(await Tool(type, provider).ExecuteAsync(arguments, CancellationToken.None));
            result.ShouldContain("disabled", customMessage: $"{type.Name}: {result}");
        }
    }

    [Theory]
    [InlineData(typeof(StageStoreSetupTool), "defaultShippingCountry,storeCurrencyCode,storeName")]
    [InlineData(typeof(StageProviderHandoffTool), "alias,category")]
    public async Task ValuesTheAssistantDidNotMention_AreNotPassedOn(Type type, string expected)
    {
        var sent = string.Empty;
        var proposals = new Mock<IMcpProposalService>();
        proposals.Setup(p => p.StageAsync(It.IsAny<McpActionKind>(), It.IsAny<McpProposalStageContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((McpActionKind _, McpProposalStageContext _, JsonElement arguments, CancellationToken _) =>
            {
                sent = string.Join(',', arguments.EnumerateObject().Select(p => p.Name).Order());
                return new CrudResult<McpProposalDetailDto>();
            });
        var services = Services();
        services.AddCopilotStagingPolicy(allowCopilotWriteProposals: true);
        services.AddScoped(_ => proposals.Object);
        await using var provider = services.BuildServiceProvider();

        await Tool(type, provider).ExecuteAsync(Arguments[type], CancellationToken.None);

        sent.ShouldBe(expected);
    }

    private static IAITool Tool(Type type, IServiceProvider services) =>
        (IAITool)Activator.CreateInstance(type, services.GetRequiredService<IServiceScopeFactory>())!;

    private static ServiceCollection Services()
    {
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.IsAdministrator()).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        authorizer.Setup(a => a.CanMutateGlobalResourceAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        return services;
    }
}
