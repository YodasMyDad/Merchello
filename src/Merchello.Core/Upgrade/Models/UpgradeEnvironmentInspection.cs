using Merchello.Core.Upgrade.Dtos;

namespace Merchello.Core.Upgrade.Models;

/// <summary>
/// Host-level inspection data collected from the ASP.NET Core / Umbraco web host
/// (filesystem views/scripts, Data Protection persistence, Umbraco user groups, and versions).
/// </summary>
public sealed class UpgradeEnvironmentInspection
{
    public string UmbracoVersion { get; init; } = string.Empty;
    public string MerchelloVersion { get; init; } = string.Empty;
    public string EnvironmentName { get; init; } = string.Empty;
    public bool IsDevelopment { get; init; }
    public bool HasPersistentDataProtectionKeys { get; init; }
    public string? DataProtectionSummary { get; init; }
    public bool CanManageUserGroups { get; init; }
    public List<UpgradeUserGroupDto> UserGroups { get; init; } = [];
    public bool HasCustomCheckoutViews { get; init; }
    public List<UpgradeAffectedItemDto> CheckoutViewFindings { get; init; } = [];
    public List<UpgradeAffectedItemDto> CustomAdapterJsFindings { get; init; } = [];
    public bool HasCustomEmailViews { get; init; }
    public List<UpgradeAffectedItemDto> EmailViewFindings { get; init; } = [];
}
