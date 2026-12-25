using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services;
using Merchello.Core.Upsells.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Drops a pending post-purchase charge when the gateway reports that it failed. <see cref="UpsellStatusJob"/>
/// then releases the order without the extra item on its next run. A failure that may be about another payment never
/// drops the charge: staff get a note instead. A failure that arrives before the charge is saved is kept, so the charge
/// is not saved as pending afterwards.
/// </summary>
[NotificationHandlerPriority(1650)]
public class PostPurchaseChargeFailedHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<PostPurchaseChargeFailedHandler> logger)
    : INotificationAsyncHandler<PaymentFailedNotification>
{
    public async Task HandleAsync(PaymentFailedNotification notification, CancellationToken ct)
    {
        if (notification.InvoiceId is not { } invoiceId)
        {
            return;
        }

        var failure = new PostPurchaseChargeFailure
        {
            ProviderAlias = notification.ProviderAlias,
            TransactionId = notification.TransactionId,
            Amount = notification.Amount,
            ReceivedUtc = DateTime.UtcNow
        };

        try
        {
            await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Another node may be saving the charge right now.
                    await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, ct);

                    var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
                    if (invoice == null)
                    {
                        return false;
                    }

                    if (PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) is not { } charge)
                    {
                        if (!invoice.ExtendedData.ContainsKey(PostPurchaseInvoiceState.EligibleKey))
                        {
                            return false;
                        }

                        PostPurchaseInvoiceState.AddEarlyFailure(invoice.ExtendedData, failure);
                        await db.SaveChangesAsync(ct);
                        return true;
                    }

                    if (!PostPurchaseInvoiceState.IsSameProvider(failure, charge))
                    {
                        return false;
                    }

                    var payment = $"post-purchase payment of {charge.Amount} {invoice.CurrencyCode} via {charge.ProviderAlias}";
                    var hasFailed = PostPurchaseInvoiceState.IsForCharge(failure, charge);
                    if (hasFailed)
                    {
                        invoice.ExtendedData.Remove(PostPurchaseInvoiceState.PendingChargeKey);
                    }

                    invoice.Notes.Add(new InvoiceNote
                    {
                        DateCreated = DateTime.UtcNow,
                        Author = "System",
                        VisibleToCustomer = false,
                        Description = hasFailed
                            ? $"The pending {payment} failed. The extra item was not added."
                            : $"{charge.ProviderAlias} reported a failed payment ({failure.TransactionId ?? "no transaction ID"}) that may be the " +
                              $"pending {payment} ({charge.TransactionId ?? "no transaction ID"}), or an earlier attempt. Nothing was changed. " +
                              "Check it with the payment provider. If the pending payment failed, use Release hold on the order."
                    });
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();
            }, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to clear the pending post-purchase charge on invoice {InvoiceId}.", invoiceId);
        }
    }
}
