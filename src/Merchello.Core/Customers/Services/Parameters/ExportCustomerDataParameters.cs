namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for generating a GDPR DSAR data export package for a customer.
/// </summary>
public class ExportCustomerDataParameters
{
    public required Guid CustomerId { get; set; }

    /// <summary>
    /// Whether to include outbound communication delivery metadata (emails sent). Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeOperationalLogs { get; set; } = true;

    /// <summary>
    /// Whether to include internal merchant notes (customer notes / non-customer-visible invoice notes).
    /// Defaults to <see langword="false"/> per GDPR Art. 15(4) to avoid accidentally disclosing internal staff remarks.
    /// </summary>
    public bool IncludeInternalNotes { get; set; }

    public Guid? ActorUserId { get; set; }

    public string? ActorUserName { get; set; }

    public string? ActorUserEmail { get; set; }
}
