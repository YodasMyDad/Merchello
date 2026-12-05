namespace Merchello.Core.DigitalProducts.Models;

/// <summary>
/// Result of creating download links for an invoice, distinguishing newly created links from pre-existing links.
/// </summary>
public sealed class CreateDownloadLinksResult
{
    public List<DownloadLink> Links { get; init; } = [];
    public bool CreatedNewLinks { get; init; }
}
