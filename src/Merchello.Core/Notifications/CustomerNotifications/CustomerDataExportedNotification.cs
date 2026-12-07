using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Notification published after a GDPR DSAR data export package has been generated.
/// Intentionally carries metadata only (no full PII payload).
/// </summary>
public class CustomerDataExportedNotification(
    Guid customerId,
    DateTime exportedAtUtc,
    string? exportedBy) : MerchelloNotification
{
    public Guid CustomerId { get; } = customerId;

    public DateTime ExportedAtUtc { get; } = exportedAtUtc;

    public string? ExportedBy { get; } = exportedBy;
}
