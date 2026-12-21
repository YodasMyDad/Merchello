using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Seo.Models;

/// <summary>
/// Store- and culture-scoped HTTP redirect rule (301/302) for virtual Merchello product URLs
/// and merchant-managed manual overrides. Always explicitly activated or created by merchants.
/// </summary>
public class UrlRedirect
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Owning store ID, or null for legacy/global default-store rows.
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Optional Umbraco culture code (e.g. "da-DK"), or null for default/culture-agnostic redirects.
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Non-null normalized lowercase culture key (empty string when <see cref="Culture"/> is null)
    /// used in paired filtered unique indexes for consistent SQLite and SQL Server uniqueness.
    /// </summary>
    public string CultureKey { get; set; } = string.Empty;

    /// <summary>
    /// Normalized lowercase relative source path beginning with '/' and without trailing slash or query string.
    /// </summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// Normalized lowercase relative target path beginning with '/' (never an external URL).
    /// </summary>
    public string TargetPath { get; set; } = string.Empty;

    /// <summary>
    /// HTTP redirect status code (301 Permanent or 302 Temporary).
    /// </summary>
    public int StatusCode { get; set; } = 301;

    /// <summary>
    /// Optional linked product root ID (set to null if the product is deleted).
    /// </summary>
    public Guid? ProductRootId { get; set; }

    /// <summary>
    /// True when activated by a merchant from a <see cref="ProductUrlHistory"/> change entry;
    /// false for manually entered redirect rules.
    /// </summary>
    public bool IsFromHistory { get; set; }

    /// <summary>
    /// Optional actor name (backoffice user) who created or activated the redirect.
    /// </summary>
    public string? CreatedBy { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public virtual ProductRoot? ProductRoot { get; set; }
}
