using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Catalog;

public sealed class RebuildProductFeedActionSettings
{
    [Required]
    [Field(
        Label = "Product Feed",
        Description = "The Merchello product feed to rebuild (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.ProductFeedPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string FeedId { get; set; } = string.Empty;
}
