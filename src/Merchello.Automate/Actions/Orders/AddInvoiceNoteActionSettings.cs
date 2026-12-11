using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class AddInvoiceNoteActionSettings
{
    [Required]
    [Field(
        Label = "Invoice",
        Description = "Choose the Merchello invoice to annotate.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Note Text",
        Description = "Timeline note text to add to the invoice (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.TextArea,
        SupportsBindings = true,
        SortOrder = 2)]
    public string Text { get; set; } = string.Empty;

    [Field(
        Label = "Visible to Customer",
        Description = "When checked, the note is marked customer-visible; leave unchecked for internal staff notes.",
        SortOrder = 3)]
    public bool VisibleToCustomer { get; set; }
}
