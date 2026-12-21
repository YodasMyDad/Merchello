using Merchello.Core.ApiKeys.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.ApiKeys.Factories;

/// <summary>
/// Stateless factory for creating <see cref="CommerceApiKey"/> entities.
/// </summary>
public class CommerceApiKeyFactory
{
    public CommerceApiKey Create(CreateCommerceApiKeyEntityParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var now = DateTime.UtcNow;
        return new CommerceApiKey
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = parameters.StoreId,
            Name = parameters.Name,
            Description = parameters.Description,
            KeyPrefix = parameters.KeyPrefix,
            KeySalt = parameters.KeySalt,
            KeyHash = parameters.KeyHash,
            PermissionsJson = parameters.PermissionsJson,
            RateLimitPerMinute = parameters.RateLimitPerMinute,
            AllowedIpCidrsJson = parameters.AllowedIpCidrsJson,
            ExpiresAtUtc = parameters.ExpiresAtUtc,
            IsRevoked = false,
            CreatedByUserKey = parameters.CreatedByUserKey,
            CreatedByUserName = parameters.CreatedByUserName,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }
}
