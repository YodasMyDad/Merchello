using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpApiKeyService
{
    Task<CrudResult<CreateMcpApiKeyResultDto>> CreateApiKeyAsync(
        CreateMcpApiKeyParameters parameters,
        CancellationToken ct = default);

    Task<McpApiKeyListDto> ListApiKeysAsync(CancellationToken ct = default);

    Task<CrudResult<bool>> RevokeApiKeyAsync(
        Guid id,
        Guid actorUserKey,
        string actorUserName,
        CancellationToken ct = default);

    Task<McpApiKey?> AuthenticateApiKeyAsync(
        string rawToken,
        string? clientIpHash,
        CancellationToken ct = default);
}
