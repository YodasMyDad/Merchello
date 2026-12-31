using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Keeps a person's choice of publishing status from being undone by a schedule date that has already been used.
/// </summary>
internal static class ProductScheduleRules
{
    /// <summary>
    /// Call after a save changed the status or the schedule. Removes a past date when the save would otherwise make
    /// <see cref="ProductPublishingScheduleJob"/> act on it, although the job was not about to do so before and the
    /// date is not new: the product already had it, or an earlier save already cancelled it. The cancelled date is
    /// remembered until a different date is set, whatever happens to the status in between, so sending an old request
    /// again changes nothing. Returns true when a date was removed.
    /// </summary>
    public static bool DiscardSpentDates(
        ProductRoot productRoot,
        ProductStatus previousStatus,
        DateTime? previousPublishAtUtc,
        DateTime? previousUnpublishAtUtc,
        DateTime nowUtc)
    {
        var data = ProductRootExtendedData.For(productRoot);
        var isRemoved = false;

        if (IsAwaitingPublish(productRoot.Status, productRoot.PublishAtUtc, productRoot.UnpublishAtUtc, nowUtc) &&
            !IsAwaitingPublish(previousStatus, previousPublishAtUtc, previousUnpublishAtUtc, nowUtc) &&
            (IsSameTime(productRoot.PublishAtUtc, previousPublishAtUtc) ||
             IsSameTime(productRoot.PublishAtUtc, data.CancelledPublishAtUtc)))
        {
            data.CancelledPublishAtUtc = ToUtc(productRoot.PublishAtUtc);
            productRoot.PublishAtUtc = null;
            isRemoved = true;
        }
        else if (productRoot.PublishAtUtc.HasValue && !IsSameTime(productRoot.PublishAtUtc, data.CancelledPublishAtUtc))
        {
            data.CancelledPublishAtUtc = null;
        }

        if (IsAwaitingArchive(productRoot.Status, productRoot.UnpublishAtUtc, nowUtc) &&
            !IsAwaitingArchive(previousStatus, previousUnpublishAtUtc, nowUtc) &&
            (IsSameTime(productRoot.UnpublishAtUtc, previousUnpublishAtUtc) ||
             IsSameTime(productRoot.UnpublishAtUtc, data.CancelledUnpublishAtUtc)))
        {
            CancelUnpublish(productRoot);
            isRemoved = true;
        }
        else if (productRoot.UnpublishAtUtc.HasValue && !IsSameTime(productRoot.UnpublishAtUtc, data.CancelledUnpublishAtUtc))
        {
            data.CancelledUnpublishAtUtc = null;
        }

        return isRemoved;
    }

    /// <summary>
    /// Removes the unpublish date and remembers it, so that the same date sent again is not a new schedule.
    /// </summary>
    public static void CancelUnpublish(ProductRoot productRoot)
    {
        ProductRootExtendedData.For(productRoot).CancelledUnpublishAtUtc = ToUtc(productRoot.UnpublishAtUtc);
        productRoot.UnpublishAtUtc = null;
    }

    /// <summary>
    /// A date sent with an offset arrives as local time. Everything is stored and compared in UTC.
    /// </summary>
    public static DateTime? ToUtc(DateTime? value) => value.HasValue ? ToUtc(value.Value) : null;

    private static bool IsAwaitingPublish(
        ProductStatus status,
        DateTime? publishAtUtc,
        DateTime? unpublishAtUtc,
        DateTime nowUtc) =>
        status == ProductStatus.Draft && IsPast(publishAtUtc, nowUtc) && !IsPast(unpublishAtUtc, nowUtc);

    private static bool IsAwaitingArchive(ProductStatus status, DateTime? unpublishAtUtc, DateTime nowUtc) =>
        status == ProductStatus.Active && IsPast(unpublishAtUtc, nowUtc);

    private static bool IsPast(DateTime? value, DateTime nowUtc) => value.HasValue && ToUtc(value.Value) <= nowUtc;

    /// <summary>
    /// Callers can send a stored date back with fewer decimals, so parts of a second are not a change.
    /// </summary>
    private static bool IsSameTime(DateTime? left, DateTime? right) =>
        left.HasValue && right.HasValue &&
        (ToUtc(left.Value) - ToUtc(right.Value)).Duration() < TimeSpan.FromSeconds(1);

    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
