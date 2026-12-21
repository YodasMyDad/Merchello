namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Summary of an outbound email delivery associated with an invoice/order,
/// displayed inline in the Order Detail timeline.
/// </summary>
public class OrderEmailDeliveryDto
{
    public Guid Id { get; set; }
    public string Topic { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Recipients { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime? DateSent { get; set; }
    public int AttemptNumber { get; set; }
}
