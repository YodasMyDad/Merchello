using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Factories;

/// <summary>
/// Stateless factory for creating immutable <see cref="InventoryMovement"/> ledger entries.
/// </summary>
public class InventoryMovementFactory
{
    public InventoryMovement Create(
        Guid productId,
        Guid warehouseId,
        InventoryMovementType movementType,
        int stockBefore,
        int stockAfter,
        int reservedBefore,
        int reservedAfter,
        string? reason = null,
        Guid? referenceId = null,
        string? referenceType = null,
        string? actorName = null)
    {
        return new InventoryMovement
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductId = productId,
            WarehouseId = warehouseId,
            MovementType = movementType,
            QuantityDelta = stockAfter - stockBefore,
            ReservedDelta = reservedAfter - reservedBefore,
            StockBefore = stockBefore,
            StockAfter = stockAfter,
            ReservedBefore = reservedBefore,
            ReservedAfter = reservedAfter,
            Reason = Truncate(reason, 500),
            ReferenceId = referenceId,
            ReferenceType = Truncate(referenceType, 50),
            ActorName = Truncate(actorName, 200),
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
