using Merchello.Core.Shared.Models;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Models;

namespace Merchello.Core.Upgrade.Services.Interfaces;

/// <summary>
/// Web-host abstraction allowing Core upgrade orchestration to inspect host filesystem views,
/// Data Protection persistence, and Umbraco user groups without direct web-layer coupling.
/// </summary>
public interface IUpgradeEnvironmentInspector
{
    Task<UpgradeEnvironmentInspection> InspectAsync(CancellationToken ct = default);

    Task<UpgradeUserGroupsResponseDto> GetUserGroupsAsync(CancellationToken ct = default);

    Task<CrudResult<GrantUserGroupsAccessResultDto>> GrantUserGroupsAccessAsync(
        GrantUserGroupsAccessDto request,
        CancellationToken ct = default);
}
