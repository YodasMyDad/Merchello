namespace Merchello.Core.Shared.Services.Interfaces;

/// <summary>
/// Resolves Umbraco media keys into raw file bytes for server-side rendering (e.g., store logos in PDFs).
/// </summary>
public interface IMediaContentResolver
{
    /// <summary>
    /// Reads the media item's binary content, returning null when the media key is empty, missing,
    /// unreadable, or exceeds safe size limits.
    /// </summary>
    Task<byte[]?> ReadMediaBytesAsync(Guid? mediaKey, CancellationToken ct = default);
}
