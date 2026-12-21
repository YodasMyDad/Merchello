using Merchello.Core.Products.Models;

namespace Merchello.Site.Shared.Components.ProductAddonSelector;

/// <summary>
/// ViewModel for rendering a product add-on or custom personalization option selector.
/// </summary>
public class ProductAddonSelectorViewModel
{
    /// <summary>
    /// The option ID.
    /// </summary>
    public string OptionId { get; set; } = string.Empty;

    /// <summary>
    /// The canonical custom property key submitted to the basket API for non-Select personalization inputs.
    /// </summary>
    public string PropertyKey { get; set; } = string.Empty;

    /// <summary>
    /// The display name for the option.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The input control type (Select, Text, TextArea, Date, Number, FileUpload).
    /// </summary>
    public OptionInputType InputType { get; set; } = OptionInputType.Select;

    /// <summary>
    /// Optional maximum text length for Text / TextArea personalization inputs.
    /// </summary>
    public int? MaxLength { get; set; }

    /// <summary>
    /// Optional regular expression validation pattern for Text / TextArea / Number inputs.
    /// </summary>
    public string? ValidationRegex { get; set; }

    /// <summary>
    /// Optional allowlisted file extensions for FileUpload inputs.
    /// </summary>
    public List<string> AllowedFileExtensions { get; set; } = [];

    /// <summary>
    /// Optional maximum file upload size in bytes for FileUpload inputs.
    /// </summary>
    public long? MaxFileSizeBytes { get; set; }

    /// <summary>
    /// The UI type to render for Select options (checkbox, dropdown, colour, image, radiobutton).
    /// </summary>
    public string UiType { get; set; } = "checkbox";

    /// <summary>
    /// Whether to use a swiper for many values (> 6).
    /// </summary>
    public bool UseSwiper { get; set; }

    /// <summary>
    /// Whether this add-on option allows selecting multiple values.
    /// </summary>
    public bool IsMultiSelect { get; set; } = true;

    /// <summary>
    /// Whether this add-on option requires at least one selected value.
    /// </summary>
    public bool IsRequired { get; set; }

    /// <summary>
    /// The currency symbol for price display.
    /// </summary>
    public string CurrencySymbol { get; set; } = "£";

    /// <summary>
    /// Number of decimal places for price formatting.
    /// </summary>
    public int DecimalPlaces { get; set; } = 2;

    /// <summary>
    /// Whether prices include tax (for display purposes).
    /// </summary>
    public bool IncludesTax { get; set; }

    /// <summary>
    /// The option values to display.
    /// </summary>
    public List<ProductAddonValueViewModel> Values { get; set; } = [];
}
