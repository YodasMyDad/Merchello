using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// A sellable line of an invoice, with the quantity it has on one side of an edit.
/// </summary>
/// <param name="Line">The line.</param>
/// <param name="Quantity">Its quantity before or after the edit.</param>
/// <param name="WarehouseId">The warehouse it is sent from.</param>
/// <param name="StoreUnitPrice">Its recorded unit price in the store currency, or null to convert it.</param>
internal sealed record EditedDiscountLine(LineItem Line, int Quantity, Guid? WarehouseId, decimal? StoreUnitPrice);
