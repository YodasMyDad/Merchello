using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Inspects Merchello's first-run store setup progress, Getting Started checklist, and store mode.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetSetupStatus,
    "Get Merchello Setup Status",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupRead,
    Tags = ["merchello", "setup", "onboarding", "checklist"])]
public sealed class GetSetupStatusTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StoreScopedToolArgs>
{
    public override string Description =>
        "Gets Merchello's live store setup status, store mode (simple vs advanced), currency/country defaults, entity counts, and Getting Started checklist items.";

    protected override string? DescribeInvocation(StoreScopedToolArgs args) =>
        string.IsNullOrWhiteSpace(args.StoreKey)
            ? "Loading Merchello store setup status"
            : $"Loading Merchello store setup status for '{args.StoreKey}'";

    protected override async Task<object> ExecuteAsync(
        StoreScopedToolArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Settings.Read);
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

        var setupService = scope.ServiceProvider.GetRequiredService<IStoreSetupService>();
        var status = await setupService.GetSetupStatusAsync(cancellationToken);
        return new
        {
            setupCompleted = status.SetupCompleted,
            setupCompletedUtc = status.SetupCompletedUtc,
            storeMode = status.StoreMode,
            isSimpleMode = status.IsSimpleMode,
            storeName = MerchelloAIOutputSanitizer.RedactText(status.StoreName),
            storeCurrencyCode = status.StoreCurrencyCode,
            defaultShippingCountry = status.DefaultShippingCountry,
            displayPricesIncTax = status.DisplayPricesIncTax,
            isShippingTaxable = status.IsShippingTaxable,
            isCurrencyLocked = status.IsCurrencyLocked,
            warehouseCount = status.WarehouseCount,
            productCount = status.ProductCount,
            taxGroupCount = status.TaxGroupCount,
            shippingOptionCount = status.ShippingOptionCount,
            hasLivePaymentProvider = status.HasLivePaymentProvider,
            availablePaymentProviders = status.AvailablePaymentProviders,
            checklist = status.Checklist.Select(c => new
            {
                key = c.Key,
                title = MerchelloAIOutputSanitizer.RedactText(c.Title),
                description = MerchelloAIOutputSanitizer.RedactText(c.Description),
                isCompleted = c.IsCompleted,
                actionLabel = c.ActionLabel,
                actionTarget = c.ActionTarget
            }).ToList()
        };
    }
}
