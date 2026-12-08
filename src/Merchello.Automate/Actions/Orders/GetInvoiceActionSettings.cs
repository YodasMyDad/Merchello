using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class GetInvoiceActionSettings
{
    [Required]
    [Field(
        Label = "Invoice ID",
        Description = "The GUID of the Merchello invoice to retrieve (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;
}
