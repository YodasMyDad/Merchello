namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Digital product download link entry in a DSAR export (never exposes raw HMAC <c>Token</c>).
/// </summary>
public class DsarDownloadLinkDto
{
    public Guid Id { get; set; }

    public Guid InvoiceId { get; set; }

    public string FileName { get; set; } = string.Empty;

    public int DownloadCount { get; set; }

    public int? MaxDownloads { get; set; }

    public DateTime? ExpiresUtc { get; set; }

    public DateTime? LastDownloadUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
