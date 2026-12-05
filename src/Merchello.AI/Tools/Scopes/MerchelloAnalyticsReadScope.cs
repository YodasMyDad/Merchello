using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for querying Merchello store overview and sales performance analytics.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.AnalyticsRead,
    Icon = "icon-chart-curve",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloAnalyticsReadScope : AIToolScopeBase;
