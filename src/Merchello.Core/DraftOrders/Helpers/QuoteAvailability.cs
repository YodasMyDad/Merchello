using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// Whether a quote can still be paid. Said when a buyer opens a recovery link, and checked again before the order is made.
/// </summary>
internal static class QuoteAvailability
{
    public const string PaidMessage = "This checkout has already been completed";
    public const string ExpiredMessage = "This quote has expired. Please request a new quote.";
    public const string ChangedMessage =
        "This draft order quote has been updated since checkout started. Please reload your payment link to review the latest total.";
    public const string UnavailableMessage = "This quote is no longer available. Please request a new quote.";

    /// <summary>Tells the buyer why the quote cannot be paid, or returns null when it can.</summary>
    /// <param name="draft">The draft order, or null when staff deleted it.</param>
    public static string? GetProblem(DraftOrder? draft) => draft?.Status switch
    {
        DraftOrderStatus.Completed => PaidMessage,
        DraftOrderStatus.Expired => ExpiredMessage,
        DraftOrderStatus.Open or DraftOrderStatus.LinkSent =>
            draft.PaymentLinkExpiresAtUtc is { } expires && expires <= DateTime.UtcNow ? ExpiredMessage : null,
        _ => UnavailableMessage
    };

    /// <summary>Whether an order was not made for one of these reasons. The buyer is told why and nothing went wrong.</summary>
    public static bool IsProblem(string message) =>
        message is PaidMessage or ExpiredMessage or ChangedMessage or UnavailableMessage;
}
