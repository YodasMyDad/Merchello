using Merchello.Core.BackInStock.Models;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// What the store does by itself after a product changes. The outcome depends on rules and on the moment, so it cannot
/// be listed as a change, but the reviewer has to know about it.
/// </summary>
internal static class McpProductWarnings
{
    private const int MaxNames = 5;

    /// <param name="scopeProvider">Null in a host without a database. There are no warnings then.</param>
    /// <param name="variantIds">Variants that get other stock or availability. Empty for a new product.</param>
    public static async Task<List<string>> FindAsync(
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider,
        IReadOnlyCollection<Guid> variantIds,
        CancellationToken ct)
    {
        var warnings = new List<string>();
        if (scopeProvider == null)
        {
            return warnings;
        }

        using var scope = scopeProvider.CreateScope();
        var (collections, waiting) = await scope.ExecuteWithContextAsync(async db =>
        {
            var names = await db.ProductCollections.AsNoTracking()
                .Where(c => c.CollectionType == CollectionType.Automated)
                .OrderBy(c => c.Name)
                .Select(c => c.Name)
                .ToListAsync(ct);
            var count = variantIds.Count == 0
                ? 0
                : await db.BackInStockSubscriptions.CountAsync(
                    s => variantIds.Contains(s.ProductId) && s.Status == BackInStockSubscriptionStatus.Active,
                    ct);
            return (names, count);
        });
        scope.Complete();

        if (collections.Count > 0)
        {
            warnings.Add($"Automated collections follow their own rules, so this change can add products to them or remove products from them: {McpProposalText.QuoteAll(collections, MaxNames)}.");
        }

        if (waiting > 0)
        {
            warnings.Add($"{waiting} customer(s) asked for an email when these products are back in stock. They get it when this change makes them available again.");
        }

        return warnings;
    }
}
