using Asp.Versioning;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Dtos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Exposes the currently authenticated backoffice user's effective Merchello permissions
/// and store-currency refund cap for UI capability gating.
/// Requires only <c>SectionAccessMerchello</c> (inherited from <see cref="MerchelloApiControllerBase"/>).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class PermissionsApiController(
    IMerchelloCurrentUserPermissionService currentUserPermissionService) : MerchelloApiControllerBase
{
    /// <summary>
    /// Gets the current backoffice user's effective Merchello permissions and refund cap.
    /// </summary>
    [HttpGet("permissions/current")]
    [ProducesResponseType<CurrentUserPermissionsDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentUserPermissionsDto>> GetCurrentUserPermissions(CancellationToken ct = default)
    {
        var dto = await currentUserPermissionService.GetCurrentUserPermissionsAsync(ct);
        return Ok(dto);
    }
}
