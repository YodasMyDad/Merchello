namespace Merchello.Core.Localization.Models;

/// <summary>
/// Represents a culture-specific alternate URL for <c>&lt;link rel="alternate" hreflang="..." /&gt;</c> SEO tags (P4.3).
/// </summary>
public sealed record ProductAlternateUrl(string Culture, string Url);
