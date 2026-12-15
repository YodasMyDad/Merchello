using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Dtos;

public class ReviewInvitationPageDto
{
    public Guid InvitationId { get; set; }

    public string StoreName { get; set; } = string.Empty;

    public string CustomerName { get; set; } = string.Empty;

    public string InvoiceNumber { get; set; } = string.Empty;

    public DateTime OrderDateUtc { get; set; }

    public bool IsExpired { get; set; }

    public bool IsCompleted { get; set; }

    public bool IsOptedOut { get; set; }

    public bool AllowPhotoUploads { get; set; } = true;

    public int MaxPhotosPerReview { get; set; } = 4;

    public int MaxPhotoSizeMb { get; set; } = 5;

    public List<ReviewInvitationProductItem> Items { get; set; } = [];
}
