using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;

namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Parameters for updating an order's status.
/// </summary>
public class UpdateOrderStatusParameters
{
    /// <summary>
    /// The order ID to update.
    /// </summary>
    public required Guid OrderId { get; set; }

    /// <summary>
    /// The new status to set.
    /// </summary>
    public required OrderStatus NewStatus { get; set; }

    /// <summary>
    /// Optional reason for the status change. It leaves the Backoffice: customers can get it by email, and suppliers,
    /// fulfilment providers and webhooks receive it.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Optional expected current status guard. When set, the transition fails cleanly if the order's
    /// current status no longer matches (e.g., concurrent cancellation or promotion).
    /// </summary>
    public OrderStatus? ExpectedCurrentStatus { get; set; }

    /// <summary>
    /// Who is asking. It becomes the owner of a hold placed here, and anyone but staff may only end a hold they own.
    /// Everything outside the post-purchase window counts as staff.
    /// </summary>
    internal OrderHoldOwner RequestedBy { get; init; } = OrderHoldOwner.Staff;

    /// <summary>
    /// Why the system makes the change, for staff only: it is saved on the timeline, and with the hold when one is
    /// placed. Use it instead of <see cref="Reason"/> for anything a customer or supplier must not read.
    /// </summary>
    internal string? InternalReason { get; init; }

    /// <summary>
    /// The same for what a member of staff wrote, with their name.
    /// </summary>
    internal InvoiceNote? StaffNote { get; init; }

    /// <summary>
    /// Why the order is put on hold and by whom, kept with the hold. Without it the hold shows the reason
    /// for the change.
    /// </summary>
    internal OrderHoldDetails? HoldDetails { get; init; }

    /// <summary>
    /// Asked in the write scope, after the locks and with the order as it is now. The answer false changes nothing.
    /// </summary>
    internal Func<MerchelloDbContext, Order, CancellationToken, Task<bool>>? IsStillWanted { get; init; }

    internal InvoiceNote? GetStaffNote() =>
        StaffNote ?? (string.IsNullOrWhiteSpace(InternalReason)
            ? null
            : new InvoiceNote
            {
                DateCreated = DateTime.UtcNow,
                Author = "System",
                Description = InternalReason,
                VisibleToCustomer = false
            });
}
