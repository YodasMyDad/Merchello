using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Subscriptions.Services.Interfaces;

/// <summary>
/// The only place that works out what a subscription charges on each renewal. Checkout shows it, the order keeps it, the
/// payment provider gets it and the renewal invoice uses it.
/// </summary>
public interface ISubscriptionRenewalQuoteService
{
    /// <summary>
    /// Works out the renewals of the subscriptions in a basket, in the currency the shopper pays in. A line that is sent
    /// from two warehouses becomes two subscriptions, so each line can have more than one quote.
    /// </summary>
    /// <param name="basket">The basket.</param>
    /// <param name="session">The checkout session with the chosen delivery options, or null when there is none yet.</param>
    /// <param name="groups">The delivery groups of the basket. Empty while they are not known.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<SubscriptionRenewalQuote>>> QuoteBasketAsync(
        Basket basket,
        CheckoutSession? session,
        IReadOnlyCollection<OrderGroup> groups,
        CancellationToken ct = default);

    /// <summary>
    /// The enabled payment providers that shoppers can subscribe with. What delivery costs on renewal can depend on them.
    /// </summary>
    Task<IReadOnlyCollection<string>> GetSubscriptionProvidersAsync(CancellationToken ct = default);

    /// <summary>
    /// Keeps the delivery terms on each subscription line of an invoice that is about to be saved.
    /// </summary>
    Task RecordOnInvoiceAsync(Invoice invoice, CancellationToken ct = default);

    /// <summary>
    /// Works out what a paid order line charges on renewal, with the delivery terms the shopper accepted.
    /// </summary>
    Task<SubscriptionRenewalQuote> QuoteLineAsync(Invoice invoice, Order order, LineItem line, CancellationToken ct = default);

    /// <summary>
    /// Works out the delivery terms again after a change of address or quantity. They stay as they are when the change
    /// makes no difference to the cost, also when the store's prices or the exchange rate changed in the meantime. Null
    /// when the option does not deliver to the address.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no exchange rate for the subscription's currency.</exception>
    Task<SubscriptionRenewalShipping?> RequoteShippingAsync(RequoteRenewalShippingParameters parameters, CancellationToken ct = default);
}
