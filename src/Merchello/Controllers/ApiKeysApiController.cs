using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.ApiKeys.Dtos;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.ApiKeys.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice management controller for scoped M2M Admin API Keys (<c>mk_live_*</c>).
/// Strictly human-Backoffice-only: M2M API key credentials cannot inspect, mint, rotate, or revoke API keys.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ApiKeysApiController(
    ICommerceApiKeyService apiKeyService,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// List M2M Admin API keys visible in the active store scope.
    /// </summary>
    [HttpGet("api-keys")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<CommerceApiKeyListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListApiKeys(CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var list = await apiKeyService.ListAsync(ct);
        return Ok(list);
    }

    /// <summary>
    /// Get a single M2M Admin API key by ID.
    /// </summary>
    [HttpGet("api-keys/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<CommerceApiKeyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetApiKey(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var key = await apiKeyService.GetByIdAsync(id, ct);
        return key == null ? NotFound() : Ok(key);
    }

    /// <summary>
    /// Returns the list of Merchello RBAC permission scopes that the current Backoffice user is allowed to assign to a new API key.
    /// </summary>
    [HttpGet("api-keys/permissions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<CommerceApiKeyPermissionOptionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public IActionResult GetAssignablePermissions()
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        var options = apiKeyService.GetAssignablePermissions(user).ToList();
        return Ok(options);
    }

    /// <summary>
    /// Create a new scoped M2M Admin API key. The plaintext <c>mk_live_*</c> key is returned ONCE in the response.
    /// </summary>
    [HttpPost("api-keys")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CreateCommerceApiKeyResultDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateApiKey(
        [FromBody] CreateCommerceApiKeyDto dto,
        CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        if (user == null)
        {
            return Unauthorized("An authenticated Backoffice user is required to create an M2M Admin API key.");
        }

        var result = await apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = dto.Name,
            Description = dto.Description,
            StoreId = dto.StoreId,
            UseExplicitStoreScope = true,
            Permissions = dto.Permissions ?? [],
            RateLimitPerMinute = dto.RateLimitPerMinute,
            AllowedIpCidrs = dto.AllowedIpCidrs,
            ExpiresInDays = dto.ExpiresInDays,
            ExpiresAtUtc = dto.ExpiresAtUtc,
            AuthorizingUser = user
        }, ct);

        if (ApiKeyCrudError(result) is { } error)
        {
            return error;
        }

        return Created($"/umbraco/api/v1/api-keys/{result.ResultObject!.ApiKey.Id}", result.ResultObject);
    }

    /// <summary>
    /// Update metadata, scopes, IP allowlist, rate limit, or expiration of an active M2M Admin API key.
    /// </summary>
    [HttpPut("api-keys/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CommerceApiKeyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateApiKey(
        Guid id,
        [FromBody] UpdateCommerceApiKeyDto dto,
        CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        if (user == null)
        {
            return Unauthorized("An authenticated Backoffice user is required to update an M2M Admin API key.");
        }

        var result = await apiKeyService.UpdateAsync(new UpdateCommerceApiKeyParameters
        {
            Id = id,
            Name = dto.Name,
            Description = dto.Description,
            Permissions = dto.Permissions,
            RateLimitPerMinute = dto.RateLimitPerMinute,
            AllowedIpCidrs = dto.AllowedIpCidrs,
            ExpiresAtUtc = dto.ExpiresAtUtc,
            ClearExpiration = dto.ClearExpiration,
            AuthorizingUser = user
        }, ct);

        if (ApiKeyCrudError(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Rotate an active M2M Admin API key, immediately invalidating the previous secret and returning the new plaintext key ONCE.
    /// </summary>
    [HttpPost("api-keys/{id:guid}/rotate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CreateCommerceApiKeyResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RotateApiKey(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        if (user == null)
        {
            return Unauthorized("An authenticated Backoffice user is required to rotate an M2M Admin API key.");
        }

        var result = await apiKeyService.RotateAsync(new RotateCommerceApiKeyParameters
        {
            Id = id,
            AuthorizingUser = user
        }, ct);

        if (ApiKeyCrudError(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Permanently revoke an M2M Admin API key.
    /// </summary>
    [HttpPost("api-keys/{id:guid}/revoke")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeApiKey(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        if (user == null)
        {
            return Unauthorized("An authenticated Backoffice user is required to revoke an M2M Admin API key.");
        }

        var result = await apiKeyService.RevokeAsync(new RevokeCommerceApiKeyParameters
        {
            Id = id,
            AuthorizingUser = user
        }, ct);

        if (ApiKeyCrudError(result) is { } error)
        {
            return error;
        }

        return Ok(new { revoked = true });
    }

    /// <summary>
    /// Delete a revoked or expired M2M Admin API key record.
    /// </summary>
    [HttpDelete("api-keys/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteApiKey(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeySelfManagement();
        }

        var user = ResolveBackOfficeUser();
        if (user == null)
        {
            return Unauthorized("An authenticated Backoffice user is required to delete an M2M Admin API key.");
        }

        var result = await apiKeyService.DeleteAsync(new RevokeCommerceApiKeyParameters
        {
            Id = id,
            AuthorizingUser = user
        }, ct);

        if (ApiKeyCrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
    }

    private IActionResult? ApiKeyCrudError<T>(Merchello.Core.Shared.Models.CrudResult<T> result)
    {
        if (result.Success)
        {
            return null;
        }

        var firstError = result.Messages
            .FirstOrDefault(m => m.ResultMessageType == Merchello.Core.Shared.Models.Enums.ResultMessageType.Error)
            ?.Message;
        if (!string.IsNullOrWhiteSpace(firstError) &&
            (firstError.Contains("Cannot grant permission", StringComparison.OrdinalIgnoreCase) ||
             firstError.Contains("You do not have permission", StringComparison.OrdinalIgnoreCase) ||
             firstError.Contains("You do not have access", StringComparison.OrdinalIgnoreCase) ||
             firstError.Contains("requires Administrator access", StringComparison.OrdinalIgnoreCase)))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = firstError });
        }

        return CrudError(result);
    }

    private IUser? ResolveBackOfficeUser() =>
        GlobalResourceAuthorizationHelper.GetCurrentBackOfficeUser(
            backOfficeSecurityAccessor,
            authorizationHelper,
            User);

    private IActionResult ForbidApiKeySelfManagement() =>
        StatusCode(
            StatusCodes.Status403Forbidden,
            new { error = "M2M Admin API keys cannot view, create, modify, rotate, or revoke API keys. Use an Umbraco Backoffice user session." });
}
