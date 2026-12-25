using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;

namespace Merchello.Services;

/// <summary>
/// Adds the holds on an invoice's orders to the order detail.
/// </summary>
internal static class OrderHoldDtoMapping
{
    public static void AddHolds(this OrderDetailDto detail, IReadOnlyList<OrderHold> holds)
    {
        foreach (var hold in holds)
        {
            if (detail.Orders.Find(o => o.Id == hold.OrderId) is { } order)
            {
                order.Hold = Map(hold, order);
            }
        }
    }

    private static OrderHoldDto Map(OrderHold hold, FulfillmentOrderDto order) => new()
    {
        Version = hold.Version,
        Source = hold.Source.ToString(),
        PlacedByName = hold.PlacedByName,
        PlacedAtUtc = hold.PlacedAtUtc,
        Reason = hold.Reason,
        ReleaseStatus = hold.ReleaseStatus,
        ReleaseStatusLabel = hold.ReleaseStatus.ToLabel(),
        SubmitsToFulfilmentProvider = hold is { IsSettled: true, ReleaseStatus: OrderStatus.ReadyToFulfill } &&
                                      !string.IsNullOrWhiteSpace(order.FulfilmentProviderKey) &&
                                      order.SupplierDirectSubmissionTrigger != nameof(SupplierDirectSubmissionTrigger.ExplicitRelease),
        Warnings = hold.Warnings.Select(w => w.ToString()).ToList()
    };
}
