using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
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

        var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
        var overview = await dataSyncService.GetOverviewAsync(cancellationToken);
        var adapters = dataSyncService.GetAdapters();

        var canReadCustomers = authorizer.HasPermission(MerchelloPermissions.Customers.Read);
        var canReadOrders = authorizer.HasPermission(MerchelloPermissions.Orders.Read);
        var canReadSettings = authorizer.HasPermission(MerchelloPermissions.Settings.Read);
        var canReadReviews = authorizer.HasPermission(MerchelloPermissions.Reviews.Read);

        bool IsAuthorizedEntityType(DataSyncEntityType entityType) => entityType switch
        {
            DataSyncEntityType.Products or DataSyncEntityType.Inventory => true,
            DataSyncEntityType.Customers => canReadCustomers,
            DataSyncEntityType.Orders => canReadOrders,
            DataSyncEntityType.Shipping => canReadSettings,
            DataSyncEntityType.Reviews => canReadReviews,
            _ => false
        };

        var filteredRecentRuns = overview.RecentRuns
            .Where(r => IsAuthorizedEntityType(r.EntityType))
            .ToList();
        var filteredActiveRun = overview.ActiveRun is not null && IsAuthorizedEntityType(overview.ActiveRun.EntityType)
            ? overview.ActiveRun
            : null;

        // A number that the user may not see is left empty: a zero would say that there are none.
        var sanitizedOverview = new
        {
            overview.ProductRootCount,
            overview.VariantCount,
            overview.WarehouseCount,
            CustomerCount = canReadCustomers ? overview.CustomerCount : (int?)null,
            CustomerAddressCount = canReadCustomers ? overview.CustomerAddressCount : (int?)null,
            TotalInvoiceCount = canReadOrders ? overview.TotalInvoiceCount : (int?)null,
            ImportedInvoiceCount = canReadOrders ? overview.ImportedInvoiceCount : (int?)null,
            ShippingOptionCount = canReadSettings ? overview.ShippingOptionCount : (int?)null,
            ReviewCount = canReadReviews ? overview.ReviewCount : (int?)null,
            overview.StoreCurrencyCode,
            overview.InvoiceNumberPrefix,
            overview.IsSimpleMode,
            overview.DefaultWarehouseId,
            activeRun = SanitizeRun(filteredActiveRun),
            recentRuns = filteredRecentRuns.Select(SanitizeRun).ToList(),
            overview.Adapters
        };

        return new
        {
            overview = sanitizedOverview,
            adapters,
            withheld = MerchelloAIToolResults.JoinWithheldNotes(
                MerchelloAIToolResults.GetWithheldNote("Customer counts and runs are", canReadCustomers, MerchelloPermissions.Customers.Read),
                MerchelloAIToolResults.GetWithheldNote("Order counts and runs are", canReadOrders, MerchelloPermissions.Orders.Read),
                MerchelloAIToolResults.GetWithheldNote("Shipping counts and runs are", canReadSettings, MerchelloPermissions.Settings.Read),
                MerchelloAIToolResults.GetWithheldNote("Review counts and runs are", canReadReviews, MerchelloPermissions.Reviews.Read))
        };
    }

    private static object? SanitizeRun(Core.DataSync.Dtos.DataSyncRunDto? run)
    {
        if (run is null)
        {
            return null;
        }

        return new
        {
            run.Id,
            run.StoreId,
            run.SessionId,
            run.Direction,
            run.DirectionLabel,
            run.EntityType,
            run.EntityTypeLabel,
            run.SourceAdapterAlias,
            run.Status,
            run.StatusLabel,
            run.StatusCssClass,
            run.CurrentStage,
            stageMessage = MerchelloAIOutputSanitizer.WrapText(run.StageMessage),
            run.TotalItems,
            run.ItemsProcessed,
            run.ItemsCreated,
            run.ItemsUpdated,
            run.ItemsSkipped,
            run.ItemsFailed,
            run.WarningCount,
            run.ErrorCount,
            run.ProgressPercent,
            requestedByUserName = MerchelloAIOutputSanitizer.WrapText(run.RequestedByUserName),
            inputFileName = MerchelloAIOutputSanitizer.WrapText(run.InputFileName),
            outputFileName = MerchelloAIOutputSanitizer.WrapText(run.OutputFileName),
            run.CanCancel,
            run.CanRevert,
            run.HasExportArtifact,
            run.HasErrorReport,
            run.HasRedirectMap,
            run.StartedAtUtc,
            run.CompletedAtUtc,
            run.RevertedAtUtc,
            run.DateCreatedUtc,
            errorMessage = MerchelloAIOutputSanitizer.WrapText(run.ErrorMessage),
            summary = run.Summary is null
                ? null
                : new
                {
                    run.Summary.CreatedCount,
                    run.Summary.UpdatedCount,
                    run.Summary.SkippedCount,
                    run.Summary.FailedCount,
                    run.Summary.ImagesDownloadedCount,
                    run.Summary.ImagesReusedCount,
                    run.Summary.BodyHtmlImagesLocalizedCount,
                    run.Summary.AddressesSavedCount,
                    run.Summary.LineItemsLinkedBySkuCount,
                    run.Summary.LineItemsLinkedByTitleCount,
                    run.Summary.LineItemsHistoricalSnapshotCount,
                    run.Summary.RedirectEntriesCount,
                    run.Summary.RevertedRecordCount,
                    verificationMessage = MerchelloAIOutputSanitizer.WrapText(run.Summary.VerificationMessage)
                }
        };
    }
}
