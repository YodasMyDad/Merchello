using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class ResendOrderEmailParameters
{
    public required Guid InvoiceId { get; init; }
    public OrderEmailType EmailType { get; init; } = OrderEmailType.OrderConfirmation;
    public Guid? ShipmentId { get; init; }
    public string? RecipientEmail { get; init; }
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
