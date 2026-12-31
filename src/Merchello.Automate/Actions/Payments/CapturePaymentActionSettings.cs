using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class CapturePaymentActionSettings
{
    [Required]
    [Field(
        Label = "Payment",
        Description = "Choose the authorized Merchello payment to capture.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string PaymentId { get; set; } = string.Empty;

    [Field(
        Label = "Amount (Optional)",
        Description = "Optional partial capture amount in the invoice's currency, for example 12.50 or a ${...} binding. Leave blank to capture the authorized amount, but no more than the order still owes.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Decimal,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string? Amount { get; set; }

    [Field(
        Label = "Manual Capture (Offline)",
        Description = "When checked, records the capture locally without invoking the external payment gateway API.",
        SortOrder = 3)]
    public bool IsManualCapture { get; set; }

    [Field(
        Label = "Idempotency Key (Optional)",
        Description = "Leave blank to capture once for each run and each loop round, however often the step is retried. If you enter a key inside a loop, bind a different value for each round: a capture with a key that was used before does not happen again.",
        Group = "Advanced",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 10)]
    public string? IdempotencyKey { get; set; }
}
