namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Umbraco root content node option for binding a store to a site root.
/// </summary>
public class StoreUmbracoRootOptionDto
{
    public Guid Key { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Url { get; set; }
}
