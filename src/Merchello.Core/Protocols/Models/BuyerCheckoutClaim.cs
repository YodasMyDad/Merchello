using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// The buyer of an agent's checkout session pays on the shop's checkout page, so the agent can no longer pay.
/// </summary>
/// <param name="SessionId">The session.</param>
/// <param name="Stamp">Identifies this claim, so that releasing it never releases a later one.</param>
/// <param name="Source">Where the order comes from: the agent keeps following it.</param>
public sealed record BuyerCheckoutClaim(Guid SessionId, string Stamp, InvoiceSource Source);
