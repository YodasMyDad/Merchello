namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request DTO for executing a customer merge.
/// </summary>
public class MergeCustomersDto
{
    /// <summary>
    /// Customer record to be absorbed and deleted.
    /// </summary>
    public required Guid SourceCustomerId { get; set; }

    /// <summary>
    /// Surviving canonical customer record.
    /// </summary>
    public required Guid TargetCustomerId { get; set; }

    /// <summary>
    /// Optional conflict resolution strategies.
    /// </summary>
    public CustomerMergeConflictResolutionDto? Resolution { get; set; }
}
