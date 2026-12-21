using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Manages merchant-defined custom order sub-statuses layered on top of Merchello's core <see cref="OrderStatus"/> enum.
/// </summary>
public interface ICustomOrderStatusService
{
    Task<List<CustomOrderStatus>> GetAllAsync(CancellationToken ct = default);

    Task<CustomOrderStatus?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<CustomOrderStatus?> GetByAliasAsync(string alias, CancellationToken ct = default);

    Task<CrudResult<CustomOrderStatus>> CreateAsync(CreateCustomOrderStatusParameters parameters, CancellationToken ct = default);

    Task<CrudResult<CustomOrderStatus>> UpdateAsync(UpdateCustomOrderStatusParameters parameters, CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default);

    Task<CrudResult<Order>> AssignToOrderAsync(AssignCustomOrderStatusParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Atomically updates the display order of custom order statuses in the active store scope.
    /// </summary>
    Task<CrudResult<bool>> ReorderAsync(List<Guid> orderedIds, CancellationToken ct = default)
        => Task.FromResult(new CrudResult<bool> { ResultObject = false });
}
