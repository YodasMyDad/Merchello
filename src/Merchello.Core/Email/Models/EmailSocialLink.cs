namespace Merchello.Core.Email.Models;

/// <summary>
/// A store-configured social or website link rendered in email footers.
/// </summary>
public class EmailSocialLink
{
    /// <summary>
    /// Social platform key (e.g., "website", "instagram", "facebook", "x", "linkedin", "youtube", "tiktok", "pinterest").
    /// </summary>
    public string Platform { get; set; } = string.Empty;

    /// <summary>
    /// Optional human-readable link label (falls back to formatted platform name when empty).
    /// </summary>
    public string? Label { get; set; }

    /// <summary>
    /// Absolute HTTP/HTTPS URL for the social profile or website.
    /// </summary>
    public string Url { get; set; } = string.Empty;
}
