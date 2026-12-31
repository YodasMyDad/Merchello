namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What is needed to recognise an existing product in an import file.
/// </summary>
internal sealed record ProductRootIndexEntry(Guid Id, string? RootUrl, string? RootName, string? ShopifyHandle, IReadOnlySet<string> Skus)
{
    public string ExportedHandle { get; } = ProductExportCells.Handle(ShopifyHandle, RootUrl, RootName);
}
