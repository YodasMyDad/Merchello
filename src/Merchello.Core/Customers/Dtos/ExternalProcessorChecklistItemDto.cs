namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Represents an external sub-processor reference (payment gateway customer ID, tax provider transaction ID,
/// or 3PL fulfilment order reference) that merchants should review under GDPR Art. 19 downstream notification duties.
/// </summary>
public class ExternalProcessorChecklistItemDto
{
    public string Category { get; set; } = string.Empty;

    public string Provider { get; set; } = string.Empty;

    public string ExternalReference { get; set; } = string.Empty;

    public string ActionRequired { get; set; } = string.Empty;
}
