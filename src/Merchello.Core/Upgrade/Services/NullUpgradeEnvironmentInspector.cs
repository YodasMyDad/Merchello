using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services.Interfaces;

namespace Merchello.Core.Upgrade.Services;

/// <summary>
/// Safe fallback inspector used when running outside the full web host (e.g. unit tests).
/// </summary>
public sealed class NullUpgradeEnvironmentInspector : IUpgradeEnvironmentInspector
{
    public Task<UpgradeEnvironmentInspection> InspectAsync(CancellationToken ct = default) =>
        Task.FromResult(new UpgradeEnvironmentInspection
        {
            MerchelloVersion = typeof(NullUpgradeEnvironmentInspector).Assembly.GetName().Version?.ToString(3) ?? "2.0.0",
            IsDevelopment = true,
            HasPersistentDataProtectionKeys = true,
        });

    public Task<UpgradeUserGroupsResponseDto> GetUserGroupsAsync(CancellationToken ct = default) =>
        Task.FromResult(new UpgradeUserGroupsResponseDto());

    public Task<CrudResult<GrantUserGroupsAccessResultDto>> GrantUserGroupsAccessAsync(
        GrantUserGroupsAccessDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<GrantUserGroupsAccessResultDto>();
        result.AddErrorMessage("User group management is not available in this host environment.");
        return Task.FromResult(result);
    }
}
