using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Stages a store setup proposal through the shared <see cref="IMcpProposalService"/> engine
/// so it appears in Backoffice Proposal Review and enforces all 10 write guardrails.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.StageStoreSetup,
    "Stage Merchello Store Setup Proposal",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupStage,
    Tags = ["merchello", "setup", "stage", "proposal"])]
public sealed class StageStoreSetupTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StageStoreSetupArgs>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public override string Description =>
        "Stages a Merchello initial store setup proposal (identity, mode, currency, country, tax, shipping defaults) for human review and APPLY SETUP typed confirmation in Backoffice. Never directly mutates live store settings.";

    protected override string? DescribeInvocation(StageStoreSetupArgs args) =>
        $"Staging Merchello store setup proposal for '{args.StoreName}'";

    protected override async Task<object> ExecuteAsync(
        StageStoreSetupArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Write))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Settings.Write);
        }

        if (!authorizer.IsAdministrator())
        {
            return MerchelloAIToolResults.Unauthorized("Umbraco Administrator");
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var proposalService = scope.ServiceProvider.GetRequiredService<IMcpProposalService>();
        var (userKey, userName) = authorizer.GetCurrentUser();
        var baseUrl = ResolveBaseUrl(scope.ServiceProvider);

        var stageContext = new McpProposalStageContext
        {
            CredentialKind = "copilot",
            CredentialId = userKey?.ToString("D") ?? "copilot",
            UserKey = userKey,
            UserName = userName ?? "Umbraco.AI Copilot",
            BaseUrl = baseUrl,
            CurrentUser = authorizer.GetCurrentBackOfficeUser()
        };

        var payloadElement = JsonSerializer.SerializeToElement(args, JsonOptions);
        var result = await proposalService.StageAsync(
            McpActionKind.StoreSetup,
            stageContext,
            payloadElement,
            cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            var err = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Unable to stage store setup proposal.";
            return MerchelloAIToolResults.InvalidArgument(err);
        }

        return McpStageToolHelper.FormatStagedResult(result.ResultObject, baseUrl).Data!;
    }

    private static string ResolveBaseUrl(IServiceProvider sp)
    {
        var req = sp.GetService<IHttpContextAccessor>()?.HttpContext?.Request;
        return req != null && req.Host.HasValue ? $"{req.Scheme}://{req.Host}" : string.Empty;
    }
}
