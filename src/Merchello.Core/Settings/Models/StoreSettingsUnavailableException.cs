namespace Merchello.Core.Settings.Models;

/// <summary>
/// The store's settings could not be read and were not read before. Going on with defaults could mean the wrong
/// currency or tax, so the caller must stop.
/// </summary>
public class StoreSettingsUnavailableException(string storeKey, Exception innerException)
    : InvalidOperationException(
        $"The settings of store '{storeKey}' could not be read from the database, so its currency and tax rules are not known. Try again when the database is available.",
        innerException)
{
    public string StoreKey { get; } = storeKey;
}
