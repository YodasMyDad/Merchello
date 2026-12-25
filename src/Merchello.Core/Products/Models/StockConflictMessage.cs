using Merchello.Core.Products.Dtos;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Models;

/// <summary>
/// An error message that also says which stock figure was refused, so callers need not read the text.
/// </summary>
public class StockConflictMessage : ResultMessage
{
    public required StockConflictDto Conflict { get; init; }
}
