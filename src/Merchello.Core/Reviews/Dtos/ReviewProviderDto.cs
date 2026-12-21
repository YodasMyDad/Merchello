namespace Merchello.Core.Reviews.Dtos;

public class ReviewProviderDto
{
    public string Alias { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Icon { get; set; }

    public string? IconSvg { get; set; }

    public string? Description { get; set; }

    public bool SupportsNativeReviews { get; set; }

    public bool SupportsProductReviews { get; set; }

    public bool SupportsStoreReviews { get; set; }

    public bool SupportsInvitations { get; set; }

    public bool SupportsPhotoUploads { get; set; }

    public string? SetupInstructions { get; set; }

    public bool IsActive { get; set; }

    public bool IsConfigured { get; set; }

    public bool IsStoreOverride { get; set; }

    public bool InheritsGlobal { get; set; }

    public Dictionary<string, string>? Configuration { get; set; }
}
