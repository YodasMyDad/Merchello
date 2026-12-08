namespace Merchello.Core.Settings.Services.Parameters;

public class StoreDomainInput
{
    public Guid? UmbracoRootKey { get; init; }
    public string? Hostname { get; init; }
    public string? PathPrefix { get; init; }
    public string? Culture { get; init; }
    public bool IsPrimary { get; init; }
}
