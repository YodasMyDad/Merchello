using Merchello.Core.Data;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Tax.Handlers;

/// <summary>
/// Tells staff that the tax provider still has the tax return of a refund that failed.
/// <see cref="TaxTransactionLifecycleHandler"/> uses it for the next refund.
/// </summary>
[NotificationHandlerPriority(1855)]
public class FailedRefundTaxNoteHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<FailedRefundTaxNoteHandler> logger) : INotificationAsyncHandler<PaymentRefundFailedNotification>
{
    public async Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken cancellationToken)
    {
        var refund = notification.RefundPayment;
        try
        {
            Dictionary<string, object>? extendedData;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                extendedData = await scope.ExecuteWithContextAsync(async db => (await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == refund.InvoiceId, cancellationToken))?.ExtendedData);
                scope.Complete();
            }

            if (!FailedRefundTaxReturn.Exists(extendedData, refund.Id))
            {
                return;
            }

            var provider = Read(extendedData, Constants.ExtendedDataKeys.TaxProviderAlias);
            await GiftCardStaffNotes.AddAsync(
                efCoreScopeProvider,
                logger,
                refund.InvoiceId,
                [FormattableString.Invariant($"The refund of {notification.RefundAmount:0.00} {refund.CurrencyCode} failed, but {provider} already has a tax return for it. The next refund of this order uses that return. If you do not refund the customer again, correct the return at {provider}.")],
                onlyOnce: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking the tax return of failed refund {RefundPaymentId}.", refund.Id);
        }
    }

    private static string? Read(Dictionary<string, object>? extendedData, string key) =>
        extendedData?.TryGetValue(key, out var value) == true ? value.UnwrapJsonElement()?.ToString() : null;
}
