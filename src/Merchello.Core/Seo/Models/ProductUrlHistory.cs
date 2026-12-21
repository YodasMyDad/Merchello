using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Seo.Models;

/// <summary>
/// Immutable audit entry recording when a product's <see cref="ProductRoot.RootUrl"/>, localized slug,
/// or variant <see cref="Product.Url"/> changed, along with its review/redirect resolution state.
/// </summary>
public class ProductUrlHistory
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductRootId { get; set; }

    /// <summary>
    /// Optional variant <see cref="Product.Id"/> when <see cref="ChangeKind"/> is <see cref="ProductUrlChangeKind.VariantUrl"/>.
    /// </summary>
    public Guid? ProductId { get; set; }

    /// <summary>
    /// Optional culture code (e.g. "da-DK") when <see cref="ChangeKind"/> is <see cref="ProductUrlChangeKind.LocalizedUrl"/>.
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Normalized previous relative product path (e.g. "/old-product-slug").
    /// </summary>
    public string PreviousPath { get; set; } = string.Empty;

    /// <summary>
    /// Normalized new relative product path (e.g. "/new-product-slug").
    /// </summary>
    public string NewPath { get; set; } = string.Empty;

    public ProductUrlChangeKind ChangeKind { get; set; } = ProductUrlChangeKind.RootUrl;

    public ProductUrlChangeResolution Resolution { get; set; } = ProductUrlChangeResolution.Pending;

    /// <summary>
    /// Optional linked <see cref="UrlRedirect.Id"/> when the merchant explicitly activated a redirect for this change.
    /// </summary>
    public Guid? UrlRedirectId { get; set; }

    /// <summary>
    /// Optional actor name who changed the product URL.
    /// </summary>
    public string? ChangedBy { get; set; }

    public DateTime DateChangedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? ResolvedAtUtc { get; set; }

    public string? ResolvedBy { get; set; }

    public virtual ProductRoot? ProductRoot { get; set; }

    public virtual UrlRedirect? UrlRedirect { get; set; }
}
