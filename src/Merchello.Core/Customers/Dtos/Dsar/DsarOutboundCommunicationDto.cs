namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Outbound email communication metadata in a DSAR export (omits webhook URLs, secrets, and raw internal errors).
/// </summary>
public class DsarOutboundCommunicationDto
{
    public Guid Id { get; set; }

    public string Topic { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string? Recipient { get; set; }

    public string? Subject { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime? DateSentUtc { get; set; }
}
