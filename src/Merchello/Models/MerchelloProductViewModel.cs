using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace Merchello.Models;

/// <summary>
/// View model passed to product Razor views. Implements IContentModel for Umbraco view compatibility.
/// </summary>
public class MerchelloProductViewModel : IContentModel
{
    public MerchelloProductViewModel(
        IPublishedContent content,
        ProductRoot productRoot,
        Product selectedVariant)
        : this(content, productRoot, selectedVariant, null, null, null)
    {
    }

    public MerchelloProductViewModel(
        IPublishedContent content,
        ProductRoot productRoot,
        Product selectedVariant,
        string? culture,
        ProductRootTranslationDto? translation = null,
        IReadOnlyList<ProductAlternateUrl>? alternateUrls = null,
        string? storePathPrefix = null)
    {
        Content = content;
        ProductRoot = productRoot;
        SelectedVariant = selectedVariant;
        AllVariants = productRoot.Products.ToList().AsReadOnly();
        VariantOptions = productRoot.ProductOptions.Where(o => o.IsVariant).ToList().AsReadOnly();
        AddOnOptions = productRoot.ProductOptions.Where(o => !o.IsVariant).ToList().AsReadOnly();
        Culture = culture;
        Translation = translation;
        AlternateUrls = alternateUrls ?? [];
        StorePathPrefix = string.IsNullOrWhiteSpace(storePathPrefix)
            ? string.Empty
            : "/" + storePathPrefix.Trim().Trim('/');
    }

    /// <summary>
    /// Matched store path prefix (e.g. "/uk" or empty string for root store).
    /// </summary>
    public string StorePathPrefix { get; }

    public string? Culture { get; }

    public ProductRootTranslationDto? Translation { get; }

    /// <summary>
    /// Alternate culture URLs for emitting <c>&lt;link rel="alternate" hreflang="..." /&gt;</c> tags (P4.3).
    /// </summary>
    public IReadOnlyList<ProductAlternateUrl> AlternateUrls { get; }

    public string LocalizedRootName =>
        !string.IsNullOrWhiteSpace(Translation?.RootName)
            ? Translation.RootName
            : (ProductRoot.RootName ?? string.Empty);

    public string? LocalizedDescription =>
        !string.IsNullOrWhiteSpace(Translation?.Description)
            ? Translation.Description
            : ProductRoot.Description;

    /// <summary>
    /// IContentModel implementation (for Umbraco view compatibility).
    /// Also provides access to element type properties via Properties.
    /// </summary>
    public IPublishedContent Content { get; }

    /// <summary>
    /// The full product root with all data.
    /// </summary>
    public ProductRoot ProductRoot { get; }

    /// <summary>
    /// Currently selected variant (from URL or default).
    /// </summary>
    public Product SelectedVariant { get; }

    /// <summary>
    /// All variants for building variant picker UI.
    /// </summary>
    public IReadOnlyList<Product> AllVariants { get; }

    /// <summary>
    /// Options where IsVariant == true (generate variants).
    /// </summary>
    public IReadOnlyList<ProductOption> VariantOptions { get; }

    /// <summary>
    /// Options where IsVariant == false (add-ons/modifiers).
    /// </summary>
    public IReadOnlyList<ProductOption> AddOnOptions { get; }

    /// <summary>
    /// Direct access to element properties.
    /// Prefer using Content.Value&lt;T&gt;() for type-safe access.
    /// </summary>
    public IEnumerable<IPublishedProperty> Properties => Content.Properties;

    // Pricing (from SelectedVariant)
    public decimal Price => SelectedVariant.GetEffectiveSalePricing().EffectivePrice;
    public decimal? PreviousPrice => SelectedVariant.GetEffectiveSalePricing().CompareAtPrice;
    public bool OnSale => SelectedVariant.GetEffectiveSalePricing().IsOnSale;

    // Stock (from SelectedVariant)
    public int TotalStock => SelectedVariant.ProductWarehouses.Sum(pw => pw.Stock);
    public bool AvailableForPurchase => SelectedVariant.AvailableForPurchase;
    public bool TrackStock => SelectedVariant.ProductWarehouses.Any(pw => pw.TrackStock);

    // Media (combined root + variant, respecting ExcludeRootProductImages)
    public IReadOnlyList<string> Images
    {
        get
        {
            List<string> images = new(SelectedVariant.Images);
            if (!SelectedVariant.ExcludeRootProductImages)
            {
                images.AddRange(ProductRoot.RootImages);
            }
            return images.AsReadOnly();
        }
    }

    // SEO (prefers localized translation when available, falls back to ProductRoot default)
    public string? MetaTitle =>
        !string.IsNullOrWhiteSpace(Translation?.PageTitle)
            ? Translation.PageTitle
            : (!string.IsNullOrWhiteSpace(Translation?.RootName)
                ? Translation.RootName
                : (ProductRoot.PageTitle ?? ProductRoot.RootName));
    public string? MetaDescription =>
        !string.IsNullOrWhiteSpace(Translation?.MetaDescription)
            ? Translation.MetaDescription
            : ProductRoot.MetaDescription;
    public string? CanonicalUrl => ProductRoot.CanonicalUrl;

    // URLs
    public string ProductUrl => $"{StorePathPrefix}/{ProductRoot.RootUrl?.TrimStart('/')}";
    public string SelectedVariantUrl => GetVariantUrl(SelectedVariant);

    /// <summary>
    /// Gets the URL for a specific variant.
    /// </summary>
    public string GetVariantUrl(Product variant)
    {
        if (string.IsNullOrEmpty(variant.Url) || variant.Default)
            return ProductUrl;
        return $"{StorePathPrefix}/{ProductRoot.RootUrl?.TrimStart('/')}/{variant.Url.TrimStart('/')}";
    }

    /// <summary>
    /// Checks if a variant is the currently selected one.
    /// </summary>
    public bool IsVariantSelected(Product variant)
    {
        return variant.Id == SelectedVariant.Id;
    }
}
