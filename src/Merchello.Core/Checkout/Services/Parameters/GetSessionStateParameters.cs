using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for loading checkout protocol session state.
/// </summary>
public class GetSessionStateParameters
{
    /// <summary>
    /// Basket identifier.
    /// </summary>
    public required Guid BasketId { get; init; }

    /// <summary>
    /// Additional transient validation messages (warnings/errors from the current operation)
    /// to preserve in the returned protocol state snapshot.
    /// </summary>
    public IReadOnlyList<CheckoutMessageState>? AdditionalMessages { get; init; }
}
