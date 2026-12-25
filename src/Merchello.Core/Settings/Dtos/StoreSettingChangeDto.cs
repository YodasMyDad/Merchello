using System.Text.Json;

namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// One edited store setting.
/// </summary>
public class StoreSettingChangeDto
{
    /// <summary>
    /// Path of the setting in <see cref="StoreConfigurationDto"/>, for example <c>store.pricesIncludeTax</c> or
    /// <c>checkout.orderTerms.showCheckbox</c>.
    /// </summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>
    /// The new value, in the same format as in <see cref="StoreConfigurationDto"/>. A list is replaced as a whole.
    /// </summary>
    public JsonElement Value { get; set; }

    /// <summary>
    /// The value the user was looking at. When the setting has another value by now, nothing is saved.
    /// Leave it out to overwrite without this check.
    /// </summary>
    public JsonElement ExpectedValue { get; set; }
}
