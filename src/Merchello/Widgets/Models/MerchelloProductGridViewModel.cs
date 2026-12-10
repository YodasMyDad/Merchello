namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloProductGrid</c> Razor widget.
/// </summary>
public class MerchelloProductGridViewModel
{
    public IReadOnlyList<MerchelloProductCardViewModel> Products { get; init; } = [];
    public int Columns { get; init; } = 4;
    public string? EmptyMessage { get; init; }
    public string? CardViewName { get; init; }
    public string? CssClass { get; init; }
}
