namespace Merchello.Core.Seo.Models;

/// <summary>
/// Classifies which product URL slug changed when recording a <see cref="ProductUrlHistory"/> entry.
/// </summary>
public enum ProductUrlChangeKind
{
    RootUrl = 0,
    LocalizedUrl = 10,
    VariantUrl = 20
}
