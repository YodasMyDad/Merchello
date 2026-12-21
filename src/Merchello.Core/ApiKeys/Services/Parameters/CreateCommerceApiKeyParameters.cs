using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.ApiKeys.Services.Parameters;

public class CreateCommerceApiKeyParameters
{
    public required string Name { get; init; }
    public string? Description { get; init; }

    /// <summary>
    /// Explicit store ID to pin this key to, or <see langword="null"/> for an All Stores (global) key
    /// (requires Administrator or full multi-store access).
    /// </summary>
    public Guid? StoreId { get; init; }

    /// <summary>
    /// Indicates whether <see cref="StoreId"/> was explicitly specified by the caller (true allows null = All Stores).
    /// When false, defaults to the active store from <c>IStoreContext</c>.
    /// </summary>
    public bool UseExplicitStoreScope { get; init; }

    public required IReadOnlyCollection<string> Permissions { get; init; }
    public int? RateLimitPerMinute { get; init; }
    public IReadOnlyCollection<string>? AllowedIpCidrs { get; init; }
    public int? ExpiresInDays { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public required IUser AuthorizingUser { get; init; }
}
