using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for querying Merchello invoices, orders, shipments, and abandoned checkouts.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.OrdersRead,
    Icon = "icon-receipt-dollar",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloOrdersReadScope : AIToolScopeBase;
