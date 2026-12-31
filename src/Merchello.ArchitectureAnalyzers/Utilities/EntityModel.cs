using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Merchello.ArchitectureAnalyzers.Utilities;

/// <summary>
/// The EF Core entities of <c>MerchelloDbContext</c>, read from its <c>DbSet</c> properties, and which of them belong
/// to a store. Rules ask this instead of keeping lists of names, so a new entity is covered as soon as it exists.
/// </summary>
internal sealed class EntityModel
{
    private readonly Dictionary<string, INamedTypeSymbol> _entities;
    private readonly HashSet<INamedTypeSymbol> _ownedByStore;
    private readonly HashSet<INamedTypeSymbol> _storeEntities;

    private EntityModel(Dictionary<string, INamedTypeSymbol> entities)
    {
        _entities = entities;
        var withStoreId = entities.Values.Where(HasStoreId).ToList();
        _ownedByStore = AddChildren(withStoreId, entities);

        // A row with a StoreId also ties what it must point to (a product, a warehouse) to that store.
        _storeEntities = AddChildren(withStoreId.Concat(withStoreId.SelectMany(entity => FindParents(entity, entities, "Guid"))), entities);
    }

    public static EntityModel Create(Compilation compilation)
    {
        var entities = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        var context = compilation.GetTypeByMetadataName("Merchello.Core.Data.MerchelloDbContext");
        foreach (var property in context?.GetMembers().OfType<IPropertySymbol>() ?? [])
        {
            if (property.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } dbSet &&
                dbSet.TypeArguments[0] is INamedTypeSymbol entity)
            {
                entities[entity.Name] = entity;
            }
        }

        return new EntityModel(entities);
    }

    /// <summary>An entity that every store shares: nothing ties a row to one store, and it is not a one-time ticket that always expires.</summary>
    public bool IsGlobalEntity(INamedTypeSymbol type) => IsEntity(type) && !_storeEntities.Contains(type) && !AlwaysExpires(type);

    /// <summary>An entity whose rows belong to a store: directly, through its parent, or through a table that assigns it to stores.</summary>
    public bool IsStoreEntity(INamedTypeSymbol type) => _storeEntities.Contains(type);

    /// <summary>An entity whose every row belongs to one store: it has a <c>StoreId</c>, or cannot exist without a parent that has one.</summary>
    public bool IsOwnedByStore(ITypeSymbol? type) => type is INamedTypeSymbol named && _ownedByStore.Contains(named);

    /// <summary>The entity itself, or the entity that a DTO describes (<c>ProductReviewDto</c>). Null for any other type.</summary>
    public INamedTypeSymbol? FindEntityOf(ITypeSymbol? type) => type is INamedTypeSymbol named
        ? IsEntity(named) ? named : _entities.TryGetValue(StripDtoSuffix(named.Name), out var entity) ? entity : null
        : null;

    /// <summary>
    /// Finds the entity a method name is about. A full name wins (<c>DeleteTaxGroupRateAsync</c> is about
    /// <c>TaxGroupRate</c>; the longest wins, and then the last). Otherwise what follows the verb may be the end of an
    /// entity name (<c>SaveCollectionTranslationAsync</c> is about <c>ProductCollectionTranslation</c>).
    /// </summary>
    public INamedTypeSymbol? FindEntityNamedIn(string methodName) => _entities.Values
        .Where(entity => ContainsWord(methodName, entity.Name))
        .OrderByDescending(entity => entity.Name.Length)
        .ThenByDescending(entity => methodName.LastIndexOf(entity.Name, StringComparison.Ordinal))
        .FirstOrDefault() ?? FindEntityEndingWith(GetNoun(methodName));

    public static bool HasStoreId(ITypeSymbol type)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers("StoreId").Any(member => member is IPropertySymbol))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsEntity(INamedTypeSymbol type) =>
        _entities.TryGetValue(type.Name, out var entity) && SymbolEqualityComparer.Default.Equals(entity, type);

    /// <summary>When several entities end with the noun, a store's own one wins: the rule must not guess that a row is shared.</summary>
    private INamedTypeSymbol? FindEntityEndingWith(string noun) => noun.Length == 0
        ? null
        : _entities.Values
            .Where(entity => entity.Name.EndsWith(noun, StringComparison.Ordinal) ||
                             noun.EndsWith("s", StringComparison.Ordinal) && entity.Name.EndsWith(noun.Substring(0, noun.Length - 1), StringComparison.Ordinal))
            .OrderByDescending(IsStoreEntity)
            .ThenBy(entity => entity.Name.Length)
            .FirstOrDefault();

    /// <summary><c>SaveCollectionTranslationAsync</c> becomes <c>CollectionTranslation</c>.</summary>
    private static string GetNoun(string methodName)
    {
        var name = methodName.EndsWith("Async", StringComparison.Ordinal) ? methodName.Substring(0, methodName.Length - 5) : methodName;
        var start = 1;
        while (start < name.Length && !char.IsUpper(name[start]))
        {
            start++;
        }

        return start < name.Length ? name.Substring(start) : string.Empty;
    }

    private static string StripDtoSuffix(string name) =>
        name.EndsWith("Dto", StringComparison.Ordinal) ? name.Substring(0, name.Length - 3) : name;

    private static bool AlwaysExpires(INamedTypeSymbol type) =>
        type.GetMembers("ExpiresAtUtc").OfType<IPropertySymbol>().Any(property => property.Type.SpecialType == SpecialType.System_DateTime);

    /// <summary>
    /// Adds the children of <paramref name="roots"/>. A child belongs to the store of the parent it cannot exist without,
    /// and of a parent that keeps it in a collection, such as the line items of an order.
    /// </summary>
    private static HashSet<INamedTypeSymbol> AddChildren(
        IEnumerable<INamedTypeSymbol> roots,
        Dictionary<string, INamedTypeSymbol> entities)
    {
        var parents = entities.Values
            .Select(entity => (
                Entity: entity,
                Parents: FindParents(entity, entities, "Guid")
                    .Concat(FindParents(entity, entities, "Nullable").Where(parent => HasCollectionOf(parent, entity)))
                    .ToList()))
            .ToList();
        var result = new HashSet<INamedTypeSymbol>(roots, SymbolEqualityComparer.Default);
        bool changed;
        do
        {
            changed = false;
            foreach (var (entity, entityParents) in parents)
            {
                changed |= entityParents.Any(result.Contains) && result.Add(entity);
            }
        }
        while (changed);

        return result;
    }

    private static bool HasCollectionOf(INamedTypeSymbol parent, INamedTypeSymbol child) =>
        parent.GetMembers().OfType<IPropertySymbol>().Any(property =>
            property.Type is INamedTypeSymbol { TypeArguments.Length: 1 } collection &&
            SymbolEqualityComparer.Default.Equals(collection.TypeArguments[0], child));

    /// <summary>The entities behind the foreign keys of an entity: required (<c>Guid XId</c>) or optional (<c>Guid? XId</c>).</summary>
    private static ImmutableArray<INamedTypeSymbol> FindParents(
        INamedTypeSymbol entity,
        Dictionary<string, INamedTypeSymbol> entities,
        string keyType)
    {
        var parents = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
        foreach (var key in entity.GetMembers().OfType<IPropertySymbol>())
        {
            if (key.Type.Name != keyType || key.Name.Length <= 2 || !key.Name.EndsWith("Id", StringComparison.Ordinal))
            {
                continue;
            }

            var name = key.Name.Substring(0, key.Name.Length - 2);
            var target = entity.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault()?.Type.Name ?? name;
            if (entities.TryGetValue(target, out var parent))
            {
                parents.Add(parent);
            }
        }

        return parents.ToImmutable();
    }

    /// <summary>True when <paramref name="word"/> is in the PascalCase name on word boundaries, singular or plural.</summary>
    private static bool ContainsWord(string name, string word)
    {
        for (var index = name.IndexOf(word, StringComparison.Ordinal); index >= 0; index = name.IndexOf(word, index + 1, StringComparison.Ordinal))
        {
            var end = index + word.Length;
            if (end < name.Length && name[end] == 's')
            {
                end++;
            }

            if (end == name.Length || !char.IsLower(name[end]))
            {
                return true;
            }
        }

        return false;
    }
}
