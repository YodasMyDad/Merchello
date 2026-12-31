namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeStoreDomainsParameters
{
    public required Guid StoreId { get; init; }

    public required IReadOnlyList<StoreDomainChange> Changes { get; init; }
}
