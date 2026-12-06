using Merchello.AI.Constants;
using Umbraco.AI.Core.Tools.Scopes;

namespace Merchello.AI.Tools.Scopes;

/// <summary>
/// Read-only tool scope for inspecting Merchello promotional discounts and voucher codes.
/// </summary>
[AIToolScope(
    MerchelloAIConstants.ToolScopes.DiscountsRead,
    Icon = "icon-tag",
    Domain = MerchelloAIConstants.ToolDomain)]
public sealed class MerchelloDiscountsReadScope : AIToolScopeBase;
