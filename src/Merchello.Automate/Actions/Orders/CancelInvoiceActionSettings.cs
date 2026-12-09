using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class CancelInvoiceActionSettings
{
    [Required]
    [Field(
        Label = "Invoice ID",
        Description = "The Merchello invoice GUID to cancel (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Cancellation Reason",
        Description = "Reason recorded on the cancelled invoice and timeline (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 2)]
    public string Reason { get; set; } = string.Empty;

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this cancellation.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
