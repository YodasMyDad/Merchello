using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Opt-in staging tool scope for proposing store setup changes, zero-secret provider handoffs,
/// and uncommitted DataSync product imports for human review inside Backoffice.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.SetupStage,
    Icon = "icon-wand",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloSetupStageScope : AIToolScopeBase;
