namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Umbraco User Group option for per-store staff access configuration.
/// </summary>
public class StoreUserGroupOptionDto
{
    public Guid Key { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
