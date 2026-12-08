using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Services.Parameters;

public class CreateStoreParameters
{
    public required string DisplayName { get; init; }
    public required string StoreKey { get; init; }
    public string? StoreCurrencyCode { get; init; }
    public string? DefaultShippingCountry { get; init; }
    public StoreMode StoreMode { get; init; } = StoreMode.Simple;
    public Guid? CloneFromStoreId { get; init; }
    public Guid? UmbracoRootKey { get; init; }
    public string? Hostname { get; init; }
    public string? PathPrefix { get; init; }
    public string? Culture { get; init; }
}
