using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Shared.Reflection
{
  /// <summary>
  /// Represents the assembly cache with the mechanism of getting implementations or instances of a given type.
  /// This is the global access point to the ExtCore type discovering mechanism.
  /// </summary>
  public class ExtensionManager(IServiceScopeFactory serviceScopeFactory)
  {
    /// <summary>
    /// Gets the first implementation of the type specified by the type parameter, or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the same type(s) is requested.
    /// </param>
    /// <returns>The first found implementation of the given type.</returns>
    public Type GetImplementation<T>(bool useCaching = false)
    {
      return GetImplementation<T>(null!, useCaching);
    }

    /// <summary>
    /// Gets the first implementation of the type specified by the type parameter and located in the assemblies
    /// filtered by the predicate, or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the same type(s) is requested.
    /// </param>
    /// <returns>The first found implementation of the given type.</returns>
    public Type GetImplementation<T>(Func<Assembly, bool>? predicate, bool useCaching = false)
    {
      return GetImplementations<T>(predicate, useCaching).FirstOrDefault()!;
    }

    /// <summary>
    /// Gets the implementations of the type specified by the type parameter.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the same type(s) is requested.
    /// </param>
    /// <returns>Found implementations of the given type.</returns>
    public IEnumerable<Type> GetImplementations<T>(bool useCaching = false)
    {
      return GetImplementations<T>(null, useCaching);
    }

    /// <summary>
    /// Gets the implementations of the type specified by the type parameter and located in the assemblies
    /// filtered by the predicate.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the same type(s) is requested.
    /// </param>
    /// <returns>Found implementations of the given type.</returns>
    public IEnumerable<Type> GetImplementations<T>(Func<Assembly, bool>? predicate, bool useCaching = false)
    {
      var type = typeof(T);
      var canUseCache = useCaching && predicate == null;

      if (canUseCache && AssemblyManager.TryGetTypes(type, out var cachedTypes))
        return cachedTypes;

      List<Type> implementations = [];

      foreach (var assembly in GetAssemblies(predicate))
      {
        if (assembly == null || assembly.IsDynamic)
          continue;

        Type[] exportedTypes;
        try
        {
          exportedTypes = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
          exportedTypes = ex.Types.Where(t => t != null && t.IsPublic).Cast<Type>().ToArray();
        }
        catch (NotSupportedException)
        {
          continue;
        }
        catch (FileNotFoundException)
        {
          continue;
        }

        foreach (var exportedType in exportedTypes)
        {
          if (type.GetTypeInfo().IsAssignableFrom(exportedType) && exportedType.GetTypeInfo().IsClass)
            implementations.Add(exportedType);
        }
      }

      if (canUseCache)
        AssemblyManager.CacheTypes(type, implementations);

      return implementations;
    }

    /// <summary>
    /// Gets the new instance of the first implementation of the type specified by the type parameter,
    /// or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <returns>The instance of the first found implementation of the given type.</returns>
    public T? GetInstance<T>(bool useCaching = false)
    {
      return GetInstance<T>(null, useCaching, []);
    }

    /// <summary>
    /// Gets the new instance (using constructor that matches the arguments) of the first implementation
    /// of the type specified by the type parameter or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <param name="args">The arguments to be passed to the constructor.</param>
    /// <returns>The instance of the first found implementation of the given type.</returns>
    public T? GetInstance<T>(bool useCaching = false, params object[] args)
    {
      return GetInstance<T>(null, useCaching, args);
    }

    /// <summary>
    /// Gets the new instance of the first implementation of the type specified by the type parameter
    /// and located in the assemblies filtered by the predicate or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <returns>The instance of the first found implementation of the given type.</returns>
    public T? GetInstance<T>(Func<Assembly, bool>? predicate, bool useCaching = false)
    {
      return GetInstances<T>(predicate, useCaching).FirstOrDefault();
    }

    /// <summary>
    /// Gets the new instance (using constructor that matches the arguments) of the first implementation
    /// of the type specified by the type parameter and located in the assemblies filtered by the predicate
    /// or null if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementation of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <param name="args">The arguments to be passed to the constructor.</param>
    /// <returns>The instance of the first found implementation of the given type.</returns>
    public T? GetInstance<T>(Func<Assembly, bool>? predicate, bool useCaching = false, params object[] args)
    {
      return GetInstances<T>(predicate, useCaching, args).FirstOrDefault();
    }

    /// <summary>
    /// Gets the new instances of the implementations of the type specified by the type parameter
    /// or empty enumeration if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <returns>The instances of the found implementations of the given type.</returns>
    public IEnumerable<T?> GetInstances<T>(bool useCaching = false)
    {
      return GetInstances<T>(null, useCaching, []);
    }

    /// <summary>
    /// Gets the new instances (using constructor that matches the arguments) of the implementations
    /// of the type specified by the type parameter or empty enumeration if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <param name="args">The arguments to be passed to the constructors.</param>
    /// <returns>The instances of the found implementations of the given type.</returns>
    public IEnumerable<T?> GetInstances<T>(bool useCaching = false, params object[] args)
    {
      return GetInstances<T>(null, useCaching, args);
    }

    /// <summary>
    /// Gets the new instances of the implementations of the type specified by the type parameter
    /// and located in the assemblies filtered by the predicate or empty enumeration
    /// if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <returns>The instances of the found implementations of the given type.</returns>
    public IEnumerable<T?> GetInstances<T>(Func<Assembly, bool>? predicate, bool useCaching = false)
    {
      return GetInstances<T>(predicate, useCaching, []);
    }

    /// <summary>
    /// Gets the new instances (using constructor that matches the arguments) of the implementations
    /// of the type specified by the type parameter and located in the assemblies filtered by the predicate
    /// or empty enumeration if no implementations found.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <param name="args">The arguments to be passed to the constructors.</param>
    /// <returns>The instances of the found implementations of the given type.</returns>
    public IEnumerable<T?> GetInstances<T>(Func<Assembly, bool>? predicate, bool useCaching = false, params object[] args)
    {
      return GetInstances<T>(predicate, useCaching, serviceProvider: null, args);
    }

    /// <summary>
    /// Gets the new instances of the implementations of the type specified by the type parameter,
    /// using the provided service provider for dependency resolution.
    /// Use this overload when instances will be cached and their dependencies need to outlive the call.
    /// </summary>
    /// <typeparam name="T">The type parameter to find implementations of.</typeparam>
    /// <param name="predicate">The predicate to filter the assemblies.</param>
    /// <param name="useCaching">
    /// Determines whether the type cache should be used to avoid assemblies scanning next time,
    /// when the instance(s) of the same type(s) is requested.
    /// </param>
    /// <param name="serviceProvider">
    /// The service provider to use for dependency resolution. If null, a new scope is created
    /// (suitable only for short-lived instances).
    /// </param>
    /// <param name="args">The arguments to be passed to the constructors.</param>
    /// <returns>The instances of the found implementations of the given type.</returns>
    public IEnumerable<T?> GetInstances<T>(Func<Assembly, bool>? predicate, bool useCaching, IServiceProvider? serviceProvider, params object[] args)
    {
      List<T?> instances = [];
      IServiceScope? ownedScope = null;

      try
      {
        // If no provider given, create a scope (caller doesn't need long-lived instances)
        if (serviceProvider == null)
        {
          ownedScope = serviceScopeFactory.CreateScope();
          serviceProvider = ownedScope.ServiceProvider;
        }

        foreach (var implementation in GetImplementations<T>(predicate, useCaching))
        {
          if (!implementation.GetTypeInfo().IsAbstract)
          {
            T? instance;
            if (args.Length > 0)
            {
              instance = (T)ActivatorUtilities.CreateInstance(serviceProvider, implementation, args);
            }
            else
            {
              instance = (T)ActivatorUtilities.CreateInstance(serviceProvider, implementation);
            }
            instances.Add(instance);
          }
        }
      }
      finally
      {
        ownedScope?.Dispose();
      }

      return instances;
    }

    private static IEnumerable<Assembly?> GetAssemblies(Func<Assembly, bool>? predicate)
    {
      if (predicate == null)
        return AssemblyManager.Assemblies;

      return AssemblyManager.Assemblies.Where(predicate!);
    }
  }
}
