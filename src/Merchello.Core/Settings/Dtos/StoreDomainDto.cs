namespace Merchello.Core.Settings.Dtos;

public class StoreDomainDto
{
    public Guid Id { get; set; }
    public Guid StoreId { get; set; }
    public Guid? UmbracoRootKey { get; set; }
    public string? Hostname { get; set; }
    public string? PathPrefix { get; set; }
    public string? Culture { get; set; }
    public bool IsPrimary { get; set; }
}
