namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// UCP operation scope used to filter <c>ucp.capabilities</c> in API responses
/// per UCP v2026-08-25 operation-scoped capability rules.
/// </summary>
public enum UcpOperationScope
{
    Checkout,
    Cart,
    Order,
    CatalogSearch,
    CatalogLookup
}
