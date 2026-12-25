using Merchello.Core.Webhooks.Models;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// A sent or waiting message whose content was removed because its customer was erased. It is never sent again.
/// </summary>
internal static class ErasedDelivery
{
    /// <summary>Takes the place of the body, the recipients and the subject.</summary>
    public const string Content = "[Redacted]";

    public const string Reason = "Its content was removed because the customer was erased, so it cannot be sent again.";

    public static bool IsErased(OutboundDelivery delivery) => delivery.RequestBody == Content;
}
