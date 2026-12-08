using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for inspecting Merchello store setup status, health checks, and masked provider configurations.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.SetupRead,
    Icon = "icon-settings",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloSetupReadScope : AIToolScopeBase;
