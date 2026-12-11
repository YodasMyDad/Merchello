using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentDisputeOpenedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Payment Provider",
        Description = "Optional payment provider filter. Leave as 'Any payment provider' to match all providers.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentProviderPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.PaymentProviderFilter,
        SortOrder = 1)]
    public string? PaymentProviderAlias { get; set; }

    [Field(
        Label = "Minimum Disputed Amount (Store Currency)",
        Description = "Only fire when the disputed amount in store currency is greater than or equal to this value.",
        SortOrder = 2)]
    public decimal? MinAmountInStoreCurrency { get; set; }
}
