using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists configured regional Markets and fixed Multi-Currency Price Lists for the active store (P4.2).
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.ListMarkets,
    "List Markets and Price Lists",
    ScopeId = MerchelloAIConstants.ToolScopes.CatalogRead,
    Tags = ["merchello", "markets", "price-lists", "multi-currency", "pricing"])]
public sealed class ListMarketsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<StoreScopedToolArgs>
{
    public override string Description =>
        "Lists active regional markets (countries, currency, rounding rule, gross tax override) and fixed price lists for the current Merchello store.";

    protected override string? DescribeInvocation(StoreScopedToolArgs args) =>
        string.IsNullOrWhiteSpace(args.StoreKey)
            ? "Listing Merchello regional markets and price lists"
            : $"Listing Merchello regional markets and price lists for '{args.StoreKey}'";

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

        var marketService = scope.ServiceProvider.GetService<IMarketService>();
        var priceListService = scope.ServiceProvider.GetService<IPriceListService>();

        var markets = marketService != null
            ? await marketService.GetMarketsAsync(includeInactive: false, cancellationToken)
            : [];
        var priceLists = priceListService != null
            ? await priceListService.GetPriceListsAsync(includeInactive: false, cancellationToken)
            : [];

        return new
        {
            marketCount = markets.Count,
            priceListCount = priceLists.Count,
            markets = markets.Select(m => new
            {
                id = m.Id,
                name = MerchelloAIOutputSanitizer.WrapText(m.Name),
                alias = m.Alias,
                currencyCode = m.CurrencyCode,
                defaultCulture = m.DefaultCulture,
                pricesIncludeTax = m.PricesIncludeTax,
                percentageAdjustment = m.PercentageAdjustment,
                roundingRule = m.RoundingRule.ToString(),
                isDefault = m.IsDefault,
                countries = m.Countries.Select(c => c.CountryCode).OrderBy(c => c).ToList()
            }).ToList(),
            priceLists = priceLists.Select(pl => new
            {
                id = pl.Id,
                name = MerchelloAIOutputSanitizer.WrapText(pl.Name),
                alias = pl.Alias,
                currencyCode = pl.CurrencyCode,
                priority = pl.Priority,
                pricesIncludeTax = pl.PricesIncludeTax,
                entryCount = pl.Entries.Count,
                assignmentCount = pl.Assignments.Count
            }).ToList()
        };
    }
}
