using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request DTO for GDPR Right-to-Erasure / customer PII anonymization.
/// </summary>
public class EraseCustomerDto
{
    [Required]
    [MaxLength(500)]
    public required string Reason { get; set; }

    /// <summary>
    /// Optional anti-accident confirmation email; when provided, must match the customer's current email
    /// case-insensitively before erasure proceeds.
    /// </summary>
    [MaxLength(254)]
    public string? ConfirmationEmail { get; set; }

    /// <summary>
    /// Opt-in flag to permanently delete the linked Umbraco Member account as well. Defaults to <see langword="false"/>.
    /// </summary>
    public bool DeleteLinkedMember { get; set; }

    /// <summary>
    /// Allows anonymization even when the customer has open/in-flight orders. Defaults to <see langword="false"/> (fail closed).
    /// </summary>
    public bool AllowEraseWithOpenOrders { get; set; }

    /// <summary>
    /// Redacts non-system invoice staff notes and order internal notes. Defaults to <see langword="true"/>.
    /// </summary>
    public bool ScrubInvoiceStaffNotes { get; set; } = true;
}
