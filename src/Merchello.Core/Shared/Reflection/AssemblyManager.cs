using System.Collections.Concurrent;
using System.Reflection;

namespace Merchello.Core.Shared.Reflection;

public static class AssemblyManager
{
    private static readonly Lock SyncLock = new();
    private static readonly HashSet<Assembly> RegisteredPluginAssemblies = [];
    private static Assembly?[] _assemblies = [];
    private static ConcurrentDictionary<Type, IEnumerable<Type>> _types = new();

    /// <summary>
    /// Gets the cached assemblies that have been set by <see cref="SetAssemblies"/> or appended via <see cref="AddAssembly"/>.
    /// </summary>
    public static IEnumerable<Assembly?> Assemblies
    {
        get
        {
            lock (SyncLock)
            {
                return _assemblies;
            }
        }
    }

    /// <summary>
    /// Gets plugin assemblies explicitly registered via <see cref="AddAssembly"/> so startup
    /// assembly discovery preserves companion packages regardless of composer execution order.
    /// </summary>
    public static IReadOnlyCollection<Assembly> GetRegisteredPluginAssemblies()
    {
        lock (SyncLock)
        {
            return RegisteredPluginAssemblies.ToArray();
        }
    }

    /// <summary>
    /// Sets the assemblies and invalidates the type cache.
    /// </summary>
    /// <param name="assems">The assemblies to set.</param>
    public static void SetAssemblies(IEnumerable<Assembly?> assems)
    {
        ArgumentNullException.ThrowIfNull(assems);

        lock (SyncLock)
        {
            _assemblies = assems.ToArray();
            _types = new ConcurrentDictionary<Type, IEnumerable<Type>>();
        }
    }

    /// <summary>
    /// Registers an additional plugin assembly for <see cref="ExtensionManager"/> discovery
    /// and invalidates the type cache. Safe to call before or after <see cref="SetAssemblies"/>.
    /// </summary>
    /// <param name="assembly">The assembly to register.</param>
    public static void AddAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        lock (SyncLock)
        {
            RegisteredPluginAssemblies.Add(assembly);

            if (!_assemblies.Contains(assembly))
            {
                _assemblies = [.. _assemblies, assembly];
                _types = new ConcurrentDictionary<Type, IEnumerable<Type>>();
            }
        }
    }

    /// <summary>
    /// Tries to get cached types for the specified type.
    /// </summary>
    public static bool TryGetTypes(Type type, out IEnumerable<Type> types)
    {
        return _types.TryGetValue(type, out types!);
    }

    /// <summary>
    /// Caches the types for the specified type.
    /// </summary>
    public static void CacheTypes(Type type, IEnumerable<Type> types)
    {
        _types[type] = types;
    }
}
