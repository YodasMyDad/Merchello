using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The chargebacks that a lost dispute takes from an invoice, and that a won appeal gives back.
/// </summary>
public partial class PaymentService
{
    /// <summary>Between the reference of a chargeback and its number, when one dispute was lost more than once.</summary>
    private const char RepeatedChargebackSeparator = '#';

    private static bool IsLostDisputeOutcome(string? outcome) =>
        string.Equals(outcome?.Trim(), "lost", StringComparison.OrdinalIgnoreCase);

    private static bool IsWonDisputeOutcome(string? outcome) =>
        string.Equals(outcome?.Trim(), "won", StringComparison.OrdinalIgnoreCase);

    private static string GetChargebackTransactionId(Payment payment, string? disputeId)
    {
        var id = disputeId != null ? $"CHB-{disputeId}" : $"CHB-{payment.Id:N}";
        return id.Length > 350 ? id[..350] : id;
    }

    private static async Task<List<Payment>> GetChargebacksOfDisputeAsync(
        MerchelloDbContext db,
        Guid paymentId,
        string chargebackTransactionId,
        CancellationToken cancellationToken) =>
        (await db.Payments
            .Where(p => p.ParentPaymentId == paymentId && p.PaymentType == PaymentType.Chargeback)
            .ToListAsync(cancellationToken))
        .Where(p => p.TransactionId == chargebackTransactionId ||
                    p.TransactionId?.StartsWith($"{chargebackTransactionId}{RepeatedChargebackSeparator}", StringComparison.Ordinal) == true)
        .ToList();

    /// <summary>
    /// Takes a chargeback back, because the dispute was won after all. The row stays, but as one that did not go through, so
    /// nothing counts it.
    /// </summary>
    private void ReverseChargeback(Payment chargeback, Invoice? invoice, string? disputeId)
    {
        chargeback.PaymentSuccess = false;
        chargeback.DisputeStatus = "won";
        var description = $"{chargeback.Description} - taken back, because the dispute was won";
        chargeback.Description = description.Length > 1000 ? description[..1000] : description;

        var amount = _currencyService.FormatAmount(Math.Abs(chargeback.Amount), chargeback.CurrencyCode);
        invoice?.Notes.Add(new InvoiceNote
        {
            DateCreated = DateTime.UtcNow,
            Author = "System",
            VisibleToCustomer = false,
            Description = $"Payment dispute {disputeId ?? chargeback.ParentPaymentId?.ToString("N")} was won after it had been lost, so the chargeback of {amount} no longer counts and the money counts as received again. An order that is still on hold for the dispute stays on hold until you release it."
        });

        logger.LogWarning(
            "Took back chargeback {ChargebackPaymentId} of {Amount} for payment {PaymentId} (InvoiceId={InvoiceId}, DisputeId={DisputeId}): the dispute was won after it had been lost.",
            chargeback.Id,
            amount,
            chargeback.ParentPaymentId,
            chargeback.InvoiceId,
            disputeId);
    }
}
