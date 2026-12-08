using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpOAuthAuthorizeRequestFactory
{
    public McpOAuthAuthorizeRequest Create(CreateMcpOAuthAuthorizeRequestParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return new McpOAuthAuthorizeRequest
        {
            Id = GuidExtensions.NewSequentialGuid,
            ClientId = parameters.ClientId,
            ClientName = parameters.ClientName,
            RedirectUri = parameters.RedirectUri,
            CodeChallenge = parameters.CodeChallenge,
            CodeChallengeMethod = parameters.CodeChallengeMethod,
            State = parameters.State,
            RequestedScopesJson = parameters.RequestedScopesJson,
            IncludeWriteProposals = parameters.IncludeWriteProposals,
            ExpiresAtUtc = DateTime.SpecifyKind(parameters.ExpiresAtUtc, DateTimeKind.Utc),
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
