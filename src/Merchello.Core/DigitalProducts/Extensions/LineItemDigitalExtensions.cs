using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DigitalProducts.Extensions;

internal static class LineItemDigitalExtensions
{
    /// <summary>
    /// Whether the buyer gets a download with this line: it is a digital product, or a bundle with a digital part.
    /// Use it for rules about the buyer's account. Whether a line has to be sent depends on
    /// <see cref="Constants.ExtendedDataKeys.IsDigital"/> alone.
    /// </summary>
    public static bool IncludesDownload(this LineItem lineItem) =>
        IsTrue(lineItem, Constants.ExtendedDataKeys.IsDigital) || IsTrue(lineItem, Constants.ExtendedDataKeys.HasDigitalPart);

    private static bool IsTrue(LineItem lineItem, string key) =>
        lineItem.ExtendedData.TryGetValue(key, out var value) &&
        value.UnwrapJsonElement() is { } unwrapped &&
        (unwrapped is true || (unwrapped is string text && bool.TryParse(text, out var parsed) && parsed));
}
