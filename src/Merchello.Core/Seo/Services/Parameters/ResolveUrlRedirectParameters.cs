namespace Merchello.Core.Seo.Services.Parameters;

public class ResolveUrlRedirectParameters
{
    public string Path { get; init; } = string.Empty;
    public string? Culture { get; init; }
    public Guid? StoreId { get; init; }
    public bool IsDefaultStore { get; init; } = true;
}
