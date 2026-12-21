using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Stages a zero-secret provider handoff proposal via <see cref="IMcpProposalService"/>
/// so the merchant enters secret credentials directly inside Umbraco Backoffice.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.StageProviderHandoff,
    "Stage Merchello Provider Handoff (Zero-Secret)",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupStage,
    Tags = ["merchello", "providers", "payments", "handoff", "stage"])]
public sealed class StageProviderHandoffTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StageProviderHandoffArgs>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public override string Description =>
        "Stages non-sensitive provider settings (payment, shipping, tax, fulfilment, exchange-rate, or address-lookup) and returns a secure Backoffice handoff URL where the merchant enters secret API keys/tokens directly. Hard-rejects any secret keys or tokens passed in arguments.";

    protected override string? DescribeInvocation(StageProviderHandoffArgs args) =>
        $"Staging zero-secret provider handoff for {args.Category} provider '{args.Alias}'";

    protected override async Task<object> ExecuteAsync(
        StageProviderHandoffArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Providers.Manage))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Providers.Manage);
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

        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var targetsGlobalProvider = storeContext == null ||
                                    storeContext.IsDefaultStore ||
                                    storeContext.IsAllStoresScope ||
                                    storeContext.CurrentStoreId == Guid.Empty;
        if (targetsGlobalProvider && !await authorizer.CanMutateGlobalResourceAsync(cancellationToken))
        {
            return MerchelloAIToolResults.Unauthorized("Global provider management (Administrator or access to all active stores)");
        }

        var proposalService = scope.ServiceProvider.GetRequiredService<IMcpProposalService>();
        var (userKey, userName) = authorizer.GetCurrentUser();
        var req = scope.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext?.Request;
        var baseUrl = req != null && req.Host.HasValue ? $"{req.Scheme}://{req.Host}" : string.Empty;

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
            McpActionKind.ProviderHandoff,
            stageContext,
            payloadElement,
            cancellationToken);

        if (!result.Success || result.ResultObject == null)
        {
            var err = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Unable to stage provider handoff.";
            return MerchelloAIToolResults.InvalidArgument(err);
        }

        return McpStageToolHelper.FormatStagedResult(result.ResultObject, baseUrl).Data!;
    }
}
