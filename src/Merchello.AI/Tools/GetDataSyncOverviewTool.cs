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
    IServiceScopeFactory serviceScopeFactory) : AIToolBase
{
    public override string Description =>
        "Gets Merchello's DataSync import/export overview, available source adapters (Shopify CSV, Merchello Extended CSV), and recent import/export runs.";

    protected override async Task<object> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Read);
        }

        if (await MerchelloAIToolResults.EnsureActiveStoreAccessAsync(scope.ServiceProvider, authorizer, cancellationToken) is { } storeDenied)
        {
            return storeDenied;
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
