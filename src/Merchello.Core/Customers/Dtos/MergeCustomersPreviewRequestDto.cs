namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request DTO for previewing a merge between two customer records.
/// </summary>
public class MergeCustomersPreviewRequestDto
{
    public required Guid SourceCustomerId { get; set; }

    public required Guid TargetCustomerId { get; set; }
}
