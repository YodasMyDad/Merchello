using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Evaluates and materializes automated (Smart) product collection memberships into
/// <c>merchelloProductRootCollections</c> for O(1) indexed storefront reads.
/// </summary>
public interface ISmartCollectionService
{
    CollectionRuleValidationResult ValidateRules(IReadOnlyCollection<CollectionRule>? rules);

    Task<SmartCollectionPreviewResultDto> PreviewRulesAsync(
        CollectionRuleMatchMode matchMode,
        IReadOnlyCollection<CollectionRule> rules,
        int maxSampleItems = 20,
        CancellationToken cancellationToken = default);

    Task<CrudResult<SmartCollectionRefreshResultDto>> RefreshCollectionAsync(
        Guid collectionId,
        CancellationToken cancellationToken = default);

    Task<int> RefreshAutomatedCollectionsForProductAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default);

    Task<int> RefreshAutomatedCollectionsForProductsAsync(
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default);

    Task<int> ReconcileAllAutomatedCollectionsAsync(CancellationToken cancellationToken = default);
}
