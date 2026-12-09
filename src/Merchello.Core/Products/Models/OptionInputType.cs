namespace Merchello.Core.Products.Models;

/// <summary>
/// Input type for non-variant product options / custom line-item personalization inputs (P5.3).
/// Defaults to <see cref="Select"/> (0) for 100% backward compatibility with existing add-on options.
/// </summary>
public enum OptionInputType
{
    Select = 0,
    Text = 10,
    TextArea = 20,
    Date = 30,
    Number = 40,
    FileUpload = 50
}
