namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// A picture the product already has (<paramref name="Reference"/>), or one that has to be downloaded.
/// </summary>
internal sealed record ProductImageSource(string? Reference, string? Url = null, int RowNumber = 0, string? AltText = null);
