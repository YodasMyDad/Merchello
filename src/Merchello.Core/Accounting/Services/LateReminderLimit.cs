using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Spreads the overdue reminders that are late over several days.
/// </summary>
/// <remarks>
/// A second or later reminder is late when the checks that should have sent it did not. Until 2.14.2, 3.14.2 and 4.14.1 none
/// was ever sent, and a site can have been switched off. Without this, all of them would go out in the first check, and a customer with
/// ten old invoices would get ten emails in one night. Reminders that are on time do not wait for anything here.
/// </remarks>
internal sealed class LateReminderLimit
{
    private const int MaxPerDay = 50;

    /// <summary>Less than a day, so that a daily check that starts a little earlier is not skipped.</summary>
    private static readonly TimeSpan OneCustomerInterval = TimeSpan.FromHours(20);

    private readonly DateTime _now;
    private readonly HashSet<Guid> _lateInvoiceIds;
    private readonly Dictionary<Guid, DateTime> _lastSentToCustomer;
    private int _left;

    public LateReminderLimit(
        IReadOnlyCollection<(Guid InvoiceId, Guid CustomerId, int SentCount, DateTime? LastSentUtc)> invoices,
        InvoiceReminderSettings settings,
        DateTime now)
    {
        _now = now;
        var checkIntervalHours = Math.Max(1, settings.CheckIntervalHours);
        _left = (int)Math.Ceiling(MaxPerDay * checkIntervalHours / 24d);

        // A reminder that is on time goes out at most one check after its interval. One missed check is no reason to wait.
        var lateBefore = now.AddDays(-settings.OverdueReminderIntervalDays).AddHours(-2 * checkIntervalHours);
        _lateInvoiceIds = invoices
            .Where(i => i.LastSentUtc < lateBefore && i.SentCount < settings.MaxOverdueReminders)
            .Select(i => i.InvoiceId)
            .ToHashSet();
        _lastSentToCustomer = invoices
            .Where(i => i.LastSentUtc != null)
            .GroupBy(i => i.CustomerId)
            .ToDictionary(g => g.Key, g => g.Max(i => i.LastSentUtc!.Value));
    }

    /// <summary>How many late reminders had to wait for a later check.</summary>
    public int HeldBack { get; private set; }

    public bool IsLate(Guid invoiceId) => _lateInvoiceIds.Contains(invoiceId);

    public bool Allows(Invoice invoice)
    {
        if (!IsLate(invoice.Id))
        {
            return true;
        }

        var isAllowed = _left > 0 &&
                        (!_lastSentToCustomer.TryGetValue(invoice.CustomerId, out var lastSent) || _now - lastSent >= OneCustomerInterval);
        HeldBack += isAllowed ? 0 : 1;
        return isAllowed;
    }

    public void RecordSent(Invoice invoice)
    {
        _lastSentToCustomer[invoice.CustomerId] = _now;
        _left -= IsLate(invoice.Id) ? 1 : 0;
    }
}
