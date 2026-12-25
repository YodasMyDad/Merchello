namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Items of one product that one order has reserved in its warehouse.
/// </summary>
internal readonly record struct OrderReservation(Guid OrderId, Guid WarehouseId, Guid ProductId, int Quantity);
