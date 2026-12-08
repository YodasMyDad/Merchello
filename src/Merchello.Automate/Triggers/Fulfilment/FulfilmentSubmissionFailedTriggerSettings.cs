using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Fulfilment;

public sealed class FulfilmentSubmissionFailedTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Fulfilment Provider Key",
        Description = "Optional fulfilment provider key filter (for example shipbob, supplier-direct).",
        SortOrder = 1)]
    public string? ProviderKey { get; set; }
}
