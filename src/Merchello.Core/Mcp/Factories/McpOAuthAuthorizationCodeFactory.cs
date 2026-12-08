using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpOAuthAuthorizationCodeFactory
{
    public McpOAuthAuthorizationCode Create(CreateMcpOAuthAuthorizationCodeParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return new McpOAuthAuthorizationCode
        {
            Id = GuidExtensions.NewSequentialGuid,
            CodeHash = parameters.CodeHash,
            ClientId = parameters.ClientId,
            UserKey = parameters.UserKey,
            UserName = parameters.UserName,
            RedirectUri = parameters.RedirectUri,
            CodeChallenge = parameters.CodeChallenge,
            CodeChallengeMethod = parameters.CodeChallengeMethod,
            ScopesJson = parameters.ScopesJson,
            ExpiresAtUtc = DateTime.SpecifyKind(parameters.ExpiresAtUtc, DateTimeKind.Utc),
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
