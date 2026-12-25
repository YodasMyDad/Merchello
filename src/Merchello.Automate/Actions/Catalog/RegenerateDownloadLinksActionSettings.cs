using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Catalog;

public sealed class RegenerateDownloadLinksActionSettings
{
    [Required]
    [Field(
        Label = "Invoice",
        Description = "Choose the paid digital-product invoice whose download links should be regenerated.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Field(
        Label = "New Expiry Days (Optional)",
        Description = "Optional override for download link expiry in days: a whole number or a ${...} binding. Leave blank to use each product's default expiry setting.",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string? NewExpiryDays { get; set; }
}
