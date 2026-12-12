using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Decorates a real <see cref="IInventoryService"/> so a test can abort the "HTTP request" from inside a
/// specific inventory call. Every call records the token it was handed, runs the optional hook, then honours
/// that token exactly like a cancellable collaborator would before delegating to the real service.
/// </summary>
internal sealed class PostAuditRequestAbortingInventoryService(IInventoryService inner) : IInventoryService
{
    /// <summary>
    /// Invoked with the interface method name before the handed token is honoured.
    /// </summary>
    public Action<string>? BeforeCall { get; set; }

    public List<(string Operation, Guid ProductId, CancellationToken Token)> Calls { get; } = [];

    public int CountOf(string operation) => Calls.Count(c => c.Operation == operation);

    public async Task<CrudResult<bool>> ReserveStockAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default)
    {
        Enter(nameof(ReserveStockAsync), productId, cancellationToken);
        return await inner.ReserveStockAsync(productId, warehouseId, quantity, cancellationToken);
    }

    public async Task<CrudResult<bool>> ReleaseReservationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default)
    {
        Enter(nameof(ReleaseReservationAsync), productId, cancellationToken);
        return await inner.ReleaseReservationAsync(productId, warehouseId, quantity, cancellationToken);
    }

    public async Task<CrudResult<bool>> AllocateStockAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default)
    {
        Enter(nameof(AllocateStockAsync), productId, cancellationToken);
        return await inner.AllocateStockAsync(productId, warehouseId, quantity, cancellationToken);
    }

    public async Task<CrudResult<bool>> ReverseAllocationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default)
    {
        Enter(nameof(ReverseAllocationAsync), productId, cancellationToken);
        return await inner.ReverseAllocationAsync(productId, warehouseId, quantity, cancellationToken);
    }

    public async Task<CrudResult<bool>> RestoreAllocationToReservationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default)
    {
        Enter(nameof(RestoreAllocationToReservationAsync), productId, cancellationToken);
        return await inner.RestoreAllocationToReservationAsync(productId, warehouseId, quantity, cancellationToken);
    }

    public Task<int> GetAvailableStockAsync(Guid productId, Guid warehouseId, CancellationToken cancellationToken = default) =>
        inner.GetAvailableStockAsync(productId, warehouseId, cancellationToken);

    public Task<CrudResult<bool>> ValidateStockAvailabilityAsync(Order order, CancellationToken cancellationToken = default) =>
        inner.ValidateStockAvailabilityAsync(order, cancellationToken);

    public Task<bool> IsStockTrackedAsync(Guid productId, Guid warehouseId, CancellationToken cancellationToken = default) =>
        inner.IsStockTrackedAsync(productId, warehouseId, cancellationToken);

    public Task<ValidateBasketStockResult> ValidateBasketStockAsync(
        IEnumerable<(Guid ProductId, Guid WarehouseId, int Quantity)> items,
        CancellationToken cancellationToken = default) =>
        inner.ValidateBasketStockAsync(items, cancellationToken);

    public async Task<CrudResult<bool>> ReserveStockWithReferenceAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid? referenceLineItemId = null,
        CancellationToken cancellationToken = default)
    {
        Enter(nameof(ReserveStockAsync), productId, cancellationToken);
        return await inner.ReserveStockWithReferenceAsync(productId, warehouseId, quantity, referenceLineItemId, cancellationToken);
    }

    private void Enter(string operation, Guid productId, CancellationToken cancellationToken)
    {
        Calls.Add((operation, productId, cancellationToken));
        BeforeCall?.Invoke(operation);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
