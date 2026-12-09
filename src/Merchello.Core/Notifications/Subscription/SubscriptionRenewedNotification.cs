using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionRenewedNotification(
    Subscriptions.Models.Subscription subscription,
    Accounting.Models.Invoice? renewalInvoice = null) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
    public Accounting.Models.Invoice? RenewalInvoice { get; } = renewalInvoice;
}
