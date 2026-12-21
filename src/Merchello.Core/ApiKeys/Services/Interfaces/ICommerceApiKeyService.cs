using Merchello.Core.ApiKeys.Dtos;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Services.Parameters;
using Merchello.Core.Shared.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.ApiKeys.Services.Interfaces;

/// <summary>
/// Manages scoped M2M Admin API Keys (<c>mk_live_*</c>) for ERP, PIM, and middleware integrations.
/// </summary>
public interface ICommerceApiKeyService
{
    Task<CrudResult<CreateCommerceApiKeyResultDto>> CreateAsync(
        CreateCommerceApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<CommerceApiKeyDto>> UpdateAsync(
        UpdateCommerceApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<CreateCommerceApiKeyResultDto>> RotateAsync(
        RotateCommerceApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<bool>> RevokeAsync(
        RevokeCommerceApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteAsync(
        RevokeCommerceApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<CommerceApiKeyListDto> ListAsync(CancellationToken ct = default);

    Task<CommerceApiKeyDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    IReadOnlyList<CommerceApiKeyPermissionOptionDto> GetAssignablePermissions(IUser? authorizingUser);

    /// <summary>
    /// Validates a raw M2M API key (<c>mk_live_*</c>) using prefix lookup + constant-time salted hash verification,
    /// checks revocation/expiry/IP allowlist, and records throttled last-used telemetry.
    /// </summary>
    Task<CommerceApiKey?> AuthenticateAsync(
        string rawKey,
        string? remoteIpAddress,
        CancellationToken ct = default);
}
