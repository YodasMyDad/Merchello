using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Inspects Merchello's DataSync import/export overview, source adapters, and recent migration activity.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetDataSyncOverview,
    "Get Merchello DataSync Overview",
    ScopeId = MerchelloAIConstants.ToolScopes.CatalogRead,
    Tags = ["merchello", "datasync", "import", "export", "catalog"])]
public sealed class GetDataSyncOverviewTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StoreScopedToolArgs>
{
    public override string Description =>
        "Gets Merchello's DataSync import/export overview, available source adapters (Shopify CSV, Merchello Extended CSV), and recent import/export runs.";

    protected override string? DescribeInvocation(StoreScopedToolArgs args) =>
        string.IsNullOrWhiteSpace(args.StoreKey)
            ? "Loading Merchello DataSync overview"
            : $"Loading Merchello DataSync overview for '{args.StoreKey}'";

    protected override async Task<object> ExecuteAsync(
        StoreScopedToolArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Read);
        }

        using var storeLease = await MerchelloAIStoreScopeHelper.EnterStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (storeLease.ErrorResult is not null)
        {
            return storeLease.ErrorResult;
        }

        var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
        var overview = await dataSyncService.GetOverviewAsync(cancellationToken);
        var adapters = dataSyncService.GetAdapters();

        return new
        {
            overview,
            adapters
        };
    }
}
