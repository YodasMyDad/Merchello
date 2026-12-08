namespace Merchello.Site.Category.Models;

public class ActiveFilterItem
{
    public Guid FilterId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public string FilterName { get; set; } = string.Empty;
    public string? HexColour { get; set; }
}
