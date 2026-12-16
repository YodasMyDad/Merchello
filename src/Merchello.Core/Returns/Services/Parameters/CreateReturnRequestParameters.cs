using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Services.Parameters;

public class CreateReturnRequestParameters
{
    public required Guid InvoiceId { get; init; }
    public Guid? OrderId { get; init; }
    public Guid? CustomerId { get; init; }
    public ReturnType ReturnType { get; init; } = ReturnType.Refund;
    public string? CustomerNotes { get; init; }
    public string? StaffNotes { get; init; }
    public required List<CreateReturnLineItemParameters> LineItems { get; init; }
    public bool IsCustomerSelfService { get; init; }
    public bool AutoApprove { get; init; }
    public string? ApprovedBy { get; init; }

    /// <summary>
    /// Backoffice staff override permitting return creation on orders not yet marked shipped.
    /// </summary>
    public bool AllowUnshippedOverride { get; init; }
}
