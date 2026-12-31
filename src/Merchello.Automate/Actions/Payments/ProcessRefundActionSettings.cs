using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class ProcessRefundActionSettings
{
    [Required]
    [Field(
        Label = "Payment",
        Description = "Choose the original Merchello payment to refund.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string PaymentId { get; set; } = string.Empty;

    [Field(
        Label = "Amount (Optional)",
        Description = "Refund amount in the payment's currency, for example 12.50 or ${trigger.amount}. Leave blank for a full refund (for manual refunds, the full remaining balance is used). A binding without a value fails the step instead of refunding everything.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Decimal,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string? Amount { get; set; }

    [Required]
    [Field(
        Label = "Reason",
        Description = "Mandatory audit reason for issuing the refund. The customer can receive this text by email. Supports ${...} bindings.",
        SupportsBindings = true,
        SortOrder = 3)]
    public string Reason { get; set; } = string.Empty;

    [Field(
        Label = "Record as Manual Refund",
        Description = "When checked, records an offline/manual refund in Merchello without calling an external payment gateway API. Still enforces refund caps and AllowFinancialMutations.",
        SortOrder = 4)]
    public bool IsManualRefund { get; set; }

    [Field(
        Label = "Idempotency Key (Optional)",
        Description = "Leave blank to refund once for each run and each loop round, however often the step is retried. If you enter a key inside a loop, bind a different value for each round: a refund with a key that was used before does not happen again.",
        Group = "Advanced",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 10)]
    public string? IdempotencyKey { get; set; }
}
