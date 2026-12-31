namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What a file changed on an order that exists. With a problem, nothing was changed.
/// </summary>
/// <param name="Kept">What the file says and the import did not take over.</param>
internal sealed record OrderSyncResult(bool IsChanged, int CreatedShipmentCount, OrderRowProblem? Problem = null, IReadOnlyList<OrderRowProblem>? Kept = null);
