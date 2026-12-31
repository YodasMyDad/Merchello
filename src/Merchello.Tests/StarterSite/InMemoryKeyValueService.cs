using System.Collections.Concurrent;
using Umbraco.Cms.Core.Services;

namespace Merchello.Tests.StarterSite;

/// <summary>Umbraco's key-value table in memory. It outlives a "restart" of the service under test.</summary>
internal sealed class InMemoryKeyValueService : IKeyValueService
{
    private readonly ConcurrentDictionary<string, string> _values = new();

    public string? GetValue(string key) => _values.GetValueOrDefault(key);

    public IReadOnlyDictionary<string, string?>? FindByKeyPrefix(string keyPrefix) =>
        _values.Where(v => v.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            .ToDictionary(v => v.Key, v => (string?)v.Value);

    public void SetValue(string key, string value) => _values[key] = value;

    public void SetValue(string key, string originValue, string newValue)
    {
        if (!TrySetValue(key, originValue, newValue))
        {
            throw new InvalidOperationException("Could not set the value.");
        }
    }

    public bool TrySetValue(string key, string originalValue, string newValue) =>
        _values.TryUpdate(key, newValue, originalValue);
}
