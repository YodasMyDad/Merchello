namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for executing GDPR Right-to-Erasure / PII anonymization on a customer record.
/// </summary>
public class EraseCustomerParameters
{
    public required Guid CustomerId { get; set; }

    public required string Reason { get; set; }

    public string? ConfirmationEmail { get; set; }

    public bool DeleteLinkedMember { get; set; }

    public bool AllowEraseWithOpenOrders { get; set; }

    public bool ScrubInvoiceStaffNotes { get; set; } = true;

    public Guid? ActorUserId { get; set; }

    public string? ActorUserName { get; set; }

    public string? ActorUserEmail { get; set; }
}
