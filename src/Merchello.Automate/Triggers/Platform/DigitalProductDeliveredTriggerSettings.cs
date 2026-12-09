using Merchello.Automate.Triggers.Base;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Triggers.Platform;

public sealed class DigitalProductDeliveredTriggerSettings : MerchelloTriggerSettingsBase
{
    [Field(
        Label = "Minimum Download Link Count",
        Description = "Optional minimum number of generated download links required to fire.",
        SortOrder = 1)]
    public int? MinLinkCount { get; set; }
}
