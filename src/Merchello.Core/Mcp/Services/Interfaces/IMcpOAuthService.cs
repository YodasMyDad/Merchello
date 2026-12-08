using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Shared.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpOAuthService
{
    Task<bool> IsMcpEnabledAsync(CancellationToken ct = default);

    Task<CrudResult<McpOAuthClientRegistrationResponseDto>> RegisterClientAsync(
        RegisterMcpOAuthClientParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<McpOAuthAuthorizeRequest>> CreateAuthorizeRequestAsync(
        ValidateMcpOAuthAuthorizeParameters parameters,
        CancellationToken ct = default);

    Task<CrudResult<McpOAuthConsentRequestDto>> GetAuthorizeRequestForConsentAsync(
        Guid requestId,
        IUser currentUser,
        CancellationToken ct = default);

    Task<CrudResult<McpOAuthConsentDecisionResultDto>> ApproveAuthorizeRequestAsync(
        Guid requestId,
        IReadOnlyList<string> approvedScopes,
        IUser currentUser,
        CancellationToken ct = default);

    Task<CrudResult<McpOAuthConsentDecisionResultDto>> DenyAuthorizeRequestAsync(
        Guid requestId,
        IUser currentUser,
        CancellationToken ct = default);

    Task<McpOAuthTokenResult> ExchangeTokenAsync(
        McpOAuthTokenRequest request,
        CancellationToken ct = default);

    Task<bool> RevokeTokenAsync(
        string token,
        string? clientId,
        CancellationToken ct = default);

    Task<McpOAuthGrantListDto> ListConnectedGrantsAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> RevokeGrantAsync(
        Guid grantId,
        Guid actorUserKey,
        string actorUserName,
        CancellationToken ct = default);
}
