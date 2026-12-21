namespace Merchello.Core.Reviews.Dtos;

public class ReviewPhotoUploadResultDto
{
    public string Token { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public long SizeBytes { get; set; }
}
