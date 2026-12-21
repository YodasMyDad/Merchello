namespace Merchello.Core.Reviews.Services.Parameters;

public class UploadReviewPhotoParameters
{
    public required Stream Content { get; init; }

    public string FileName { get; init; } = string.Empty;

    public string? ContentType { get; init; }

    public long Length { get; init; }

    public int MaxSizeMb { get; init; } = 5;
}
