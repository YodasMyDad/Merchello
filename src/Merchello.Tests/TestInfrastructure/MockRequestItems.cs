using System.Collections.Concurrent;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The items of the one request of <see cref="MockHttpContextAccessor"/>. The items of a real request are not safe for
/// use by several threads and need not be, but calls that a test runs side by side all share this request.
/// </summary>
internal sealed class MockRequestItems : ConcurrentDictionary<object, object?>, IDictionary<object, object?>
{
    /// <summary>As in ASP.NET Core, an item that is not there reads as null.</summary>
    object? IDictionary<object, object?>.this[object key]
    {
        get => TryGetValue(key, out var value) ? value : null;
        set => this[key] = value;
    }
}
