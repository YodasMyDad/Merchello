using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class GetInvoiceActionSettings
{
    [Required]
    [Field(
        Label = "Invoice",
        Description = "Choose the Merchello invoice to retrieve.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;
}
