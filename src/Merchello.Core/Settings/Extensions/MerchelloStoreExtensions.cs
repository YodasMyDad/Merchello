using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Extensions;

public static class MerchelloStoreExtensions
{
    /// <summary>
    /// The name to show for a store, also when it has no display name yet.
    /// </summary>
    public static string GetDisplayNameOrFallback(this MerchelloStore store)
    {
        if (!string.IsNullOrWhiteSpace(store.DisplayName))
        {
            return store.DisplayName;
        }

        if (!string.IsNullOrWhiteSpace(store.StoreName))
        {
            return store.StoreName;
        }

        return store.IsDefault ||
               string.Equals(store.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase)
            ? "Default Store"
            : store.StoreKey;
    }
}
