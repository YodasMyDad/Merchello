using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.Payments.Services;
using Merchello.Core.Shared.Locking;
using Merchello.Core.Shipping.Services;

namespace Merchello.Tests.Payments.Services;

/// <summary>Runs work as another server would: outside the scope and the locks of this process.</summary>
internal static class OtherServer
{
    private static readonly RequestLock[] AllLocks =
    [
        CustomerCreditLocks.Locks,
        BasketCheckoutLocks.Locks,
        DraftOrderLocks.Locks,
        OrderShipmentLocks.Locks,
        InvoicePaymentLocks.Locks
    ];

    internal static Task RunAsync(Func<Task> work) => RunAsync(async () => { await work(); return true; });

    internal static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(() =>
            {
                // A lock that the request has already is not waited for
                foreach (var stripe in AllLocks.SelectMany(locks => locks.Stripes))
                {
                    HeldLock.Enter(stripe, isTaken: false, holdsBackNotifications: false);
                }

                return work();
            });
        }
    }
}
