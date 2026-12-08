using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Catalog;

public sealed class RegenerateDownloadLinksActionSettings
{
    [Required]
    [Field(
        Label = "Invoice ID",
        Description = "The paid digital-product invoice GUID whose download links should be regenerated (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Field(
        Label = "New Expiry Days (Optional)",
        Description = "Optional override for download link expiry in days. Leave blank to use each product's default expiry setting.",
        SupportsBindings = true,
        SortOrder = 2)]
    public int? NewExpiryDays { get; set; }
}
