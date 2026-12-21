namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for streaming customer CSV exports (either explicit IDs or filtered query).
/// </summary>
public class CustomerExportParameters
{
    public List<Guid>? CustomerIds { get; init; }
    public CustomerQueryParameters Query { get; init; } = new();
}
