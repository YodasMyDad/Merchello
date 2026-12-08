using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Secure server-side storage for customer personalization file uploads (<see cref="Products.Models.OptionInputType.FileUpload"/>) (P5.3).
/// Enforces allowlisted extensions, strict byte limits, magic-byte MIME verification, and non-executable opaque storage outside wwwroot.
/// </summary>
public interface ICustomLineItemFileService
{
    Task<CustomFileUploadResult> SaveUploadAsync(
        Stream fileStream,
        string originalFileName,
        IReadOnlyList<string>? allowedExtensions = null,
        long? maxFileSizeBytes = null,
        CancellationToken ct = default);

    Task<(byte[] Content, string ContentType, string FileName)?> ReadUploadAsync(
        string opaqueToken,
        CancellationToken ct = default);
}
