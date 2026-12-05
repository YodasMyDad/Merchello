using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for querying Merchello customer profiles and purchase history.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.CustomersRead,
    Icon = "icon-users",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloCustomersReadScope : AIToolScopeBase;
