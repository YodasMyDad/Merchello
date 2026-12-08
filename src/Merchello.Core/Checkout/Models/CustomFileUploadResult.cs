namespace Merchello.Core.Checkout.Models;

public class CustomFileUploadResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public string? OpaqueToken { get; init; }
    public string? OriginalFileName { get; init; }
    public string? VerifiedContentType { get; init; }
    public long SizeBytes { get; init; }

    public static CustomFileUploadResult Succeeded(string opaqueToken, string originalFileName, string verifiedContentType, long sizeBytes) =>
        new()
        {
            Success = true,
            OpaqueToken = opaqueToken,
            OriginalFileName = originalFileName,
            VerifiedContentType = verifiedContentType,
            SizeBytes = sizeBytes
        };

    public static CustomFileUploadResult Failed(string errorMessage) =>
        new() { Success = false, ErrorMessage = errorMessage };
}
