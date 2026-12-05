using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for querying Merchello products, variants, options, and stock alerts.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.CatalogRead,
    Icon = "icon-box",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloCatalogReadScope : AIToolScopeBase;
