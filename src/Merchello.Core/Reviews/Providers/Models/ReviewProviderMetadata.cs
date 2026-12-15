namespace Merchello.Core.Reviews.Providers.Models;

/// <summary>
/// Metadata describing a pluggable review provider.
/// </summary>
public sealed record ReviewProviderMetadata
{
    public required string Alias { get; init; }

    public required string DisplayName { get; init; }

    public string? Icon { get; init; }

    public string? IconSvg { get; init; }

    public string? Description { get; init; }

    public bool SupportsNativeReviews { get; init; }

    public bool SupportsProductReviews { get; init; } = true;

    public bool SupportsStoreReviews { get; init; } = true;

    public bool SupportsInvitations { get; init; } = true;

    public bool SupportsPhotoUploads { get; init; }

    public string? SetupInstructions { get; init; }
}
