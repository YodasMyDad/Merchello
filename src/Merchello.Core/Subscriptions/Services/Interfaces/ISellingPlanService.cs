using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Subscriptions.Services.Interfaces;

/// <summary>
/// Manages Subscribe &amp; Save <see cref="SellingPlanGroup"/>s, <see cref="SellingPlan"/>s,
/// product assignments, and authoritative storefront/basket selling-plan resolution.
/// </summary>
public interface ISellingPlanService
{
    Task<List<SellingPlanGroupDto>> GetGroupsAsync(bool includeInactive = true, CancellationToken ct = default);

    Task<SellingPlanGroupDto?> GetGroupByIdAsync(Guid id, CancellationToken ct = default);

    Task<CrudResult<SellingPlanGroupDto>> CreateGroupAsync(CreateSellingPlanGroupDto dto, CancellationToken ct = default);

    Task<CrudResult<SellingPlanGroupDto>> UpdateGroupAsync(Guid id, UpdateSellingPlanGroupDto dto, CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteGroupAsync(Guid id, CancellationToken ct = default);

    Task<ProductSellingPlansDto> GetForProductRootAsync(Guid productRootId, bool activeOnly = false, CancellationToken ct = default);

    Task<Dictionary<Guid, List<SellingPlanGroupDto>>> GetActiveGroupsForProductRootsBatchAsync(
        IReadOnlyCollection<Guid> productRootIds,
        CancellationToken ct = default);

    Task<CrudResult<ProductSellingPlansDto>> SetProductSellingPlanGroupsAsync(
        Guid productRootId,
        List<Guid> sellingPlanGroupIds,
        CancellationToken ct = default);

    /// <summary>
    /// Adds or removes single selling plan groups of a product. Groups that are not named stay as they are.
    /// </summary>
    Task<CrudResult<ProductSellingPlansDto>> ChangeProductSellingPlanGroupsAsync(
        ChangeProductSellingPlansParameters parameters,
        CancellationToken ct = default) =>
        throw new NotSupportedException("This selling plan service cannot change single selling plan groups.");

    Task<SellingPlan?> GetActivePlanByIdAsync(Guid sellingPlanId, CancellationToken ct = default);

    Task<ResolvedProductSellingPlan> ResolveSellingPlanForProductAsync(
        Guid productRootId,
        Guid? sellingPlanId,
        ProductRoot? preloadedProductRoot = null,
        CancellationToken ct = default);
}
