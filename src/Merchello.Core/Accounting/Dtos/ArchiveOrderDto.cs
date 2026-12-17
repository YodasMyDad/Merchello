namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for archiving or unarchiving a single order/invoice.
/// </summary>
public class ArchiveOrderDto
{
    public bool IsArchived { get; set; } = true;
}
