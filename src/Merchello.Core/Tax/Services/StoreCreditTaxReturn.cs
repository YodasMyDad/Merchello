using Merchello.Core.Data;
using Merchello.Core.Returns.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Returns that were settled with store credit. The goods came back, so the sale is returned at the tax provider too, as it
/// is subtracted in our own tax report. No refund payment shows that, so the return itself does. A gift card that staff
/// give away has no return, and takes no sale back.
/// </summary>
internal static class StoreCreditTaxReturn
{
    /// <summary>
    /// On a return from a version that tells the provider. Older ones were possibly corrected there by hand, so they are
    /// never sent.
    /// </summary>
    public const string ExtendedDataKey = "Merchello:StoreCreditTaxReturn";

    /// <summary>Marks a return that is being settled with store credit.</summary>
    public static void Mark(Return ret) =>
        ret.ExtendedData = new Dictionary<string, object>(ret.ExtendedData) { [ExtendedDataKey] = true };

    /// <summary>
    /// The store credit that was given for returns of an invoice. It stays when the gift card is cancelled later: the goods
    /// are still back, and our reports and the refund limit keep counting it as well.
    /// </summary>
    public static async Task<List<TaxRefund>> LoadAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken cancellationToken)
    {
        var returns = await db.Returns
            .AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId && r.Status == ReturnStatus.Completed && r.GiftCardId != null && r.RefundPaymentId == null)
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.RmaNumber, r.RefundAmount, r.DateCompleted, r.DateUpdated, r.ExtendedData })
            .ToListAsync(cancellationToken);
        return returns
            .Where(r => r.RefundAmount > 0m && r.ExtendedData.ContainsKey(ExtendedDataKey))
            .Select(r => new TaxRefund(r.Id, r.RefundAmount, r.DateCompleted ?? r.DateUpdated, IsMade: true, $"Store credit for return {r.RmaNumber}"))
            .ToList();
    }
}
