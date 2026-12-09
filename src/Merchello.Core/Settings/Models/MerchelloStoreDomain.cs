using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Binds an Umbraco site root node and/or HTTP hostname + culture to a Merchello store.
/// </summary>
public class MerchelloStoreDomain
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid StoreId { get; set; }

    public MerchelloStore? Store { get; set; }

    /// <summary>
    /// Optional Umbraco content root node key bound to this store.
    /// </summary>
    public Guid? UmbracoRootKey { get; set; }

    /// <summary>
    /// Optional normalized lowercase hostname (e.g., "uk.example.com" or "example.com:443").
    /// </summary>
    public string? Hostname { get; set; }

    /// <summary>
    /// Optional URL path prefix (e.g., "/uk" or "/en-gb") for path-routed multi-store sites.
    /// </summary>
    public string? PathPrefix { get; set; }

    /// <summary>
    /// Optional culture code associated with this domain binding (e.g., "en-GB").
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Indicates whether this domain is the primary public URL for the store.
    /// </summary>
    public bool IsPrimary { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
