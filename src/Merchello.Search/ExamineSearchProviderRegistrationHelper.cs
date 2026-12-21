using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Search;

/// <summary>
/// Reflection-safe auto-configuration for <c>Umbraco.Cms.Search.Provider.Examine</c> when that optional
/// provider package is installed in the host application. Registers:
/// 1. <c>FieldOptions</c> for every <see cref="MerchelloSearchFieldNames"/> field (facetable keywords,
///    sortable/range decimals, integers, dates, and text fields) so Examine facets, ranges, and sorts work out of the box.
/// 2. The backing Examine Lucene index (or <c>_a</c>/<c>_b</c> shadow pair when <c>ZeroDowntimeIndexing</c> is enabled)
///    for Merchello's product index alias without requiring hosts using Elasticsearch/Typesense/Algolia to reference Examine.
/// </summary>
internal static class ExamineSearchProviderRegistrationHelper
{
    private sealed class ExamineFieldOptionsRegisteredMarker;

    private sealed class ExamineRegisteredAliases
    {
        public HashSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record FieldSpec(
        string PropertyName,
        string FieldValuesEnumName,
        bool Sortable = false,
        bool Facetable = false);

    private static readonly FieldSpec[] MerchelloFieldSpecs =
    [
        // Relevance text fields
        new(MerchelloSearchFieldNames.Name, "TextsR1", Sortable: true),
        new(MerchelloSearchFieldNames.LocalizedNames, "TextsR1"),
        new(MerchelloSearchFieldNames.Sku, "TextsR1"),
        new(MerchelloSearchFieldNames.Sku, "Keywords"),
        new(MerchelloSearchFieldNames.VariantNames, "TextsR2"),
        new(MerchelloSearchFieldNames.Vendor, "TextsR2"),
        new(MerchelloSearchFieldNames.Vendor, "Keywords"),
        new(MerchelloSearchFieldNames.Tags, "TextsR2"),
        new(MerchelloSearchFieldNames.Tags, "Keywords"),
        new(MerchelloSearchFieldNames.ProductTypeName, "TextsR3"),
        new(MerchelloSearchFieldNames.CollectionNames, "TextsR3"),
        new(MerchelloSearchFieldNames.Description, "Texts"),
        new(MerchelloSearchFieldNames.LocalizedDescriptions, "Texts"),

        // Exact filter & facet keyword fields
        new(MerchelloSearchFieldNames.ProductRootId, "Keywords"),
        new(MerchelloSearchFieldNames.StoreIds, "Keywords", Facetable: true),
        new(MerchelloSearchFieldNames.ProductTypeId, "Keywords", Facetable: true),
        new(MerchelloSearchFieldNames.CollectionIds, "Keywords", Facetable: true),
        new(MerchelloSearchFieldNames.FilterIds, "Keywords", Facetable: true),
        new(MerchelloSearchFieldNames.InStockWarehouses, "Keywords"),

        // Store-currency decimal range & sort fields
        new(MerchelloSearchFieldNames.MinPrice, "Decimals", Sortable: true),
        new(MerchelloSearchFieldNames.MaxPrice, "Decimals", Sortable: true),

        // Merchandising sort fields
        new(MerchelloSearchFieldNames.DateCreated, "DateTimeOffsets", Sortable: true),
        new(MerchelloSearchFieldNames.SalesCount, "Integers", Sortable: true),
        new(MerchelloSearchFieldNames.AverageRating, "Decimals", Sortable: true),
        new(MerchelloSearchFieldNames.ReviewCount, "Integers", Sortable: true),
        new(MerchelloSearchFieldNames.FeaturedOrder, "Integers", Sortable: true)
    ];

    internal static void TryConfigureExamine(IUmbracoBuilder builder, string indexAlias)
    {
        var fieldOptionsType = Type.GetType(
            "Umbraco.Cms.Search.Provider.Examine.Configuration.FieldOptions, Umbraco.Cms.Search.Provider.Examine",
            throwOnError: false);

        if (fieldOptionsType == null)
        {
            // Host is not using Umbraco.Cms.Search.Provider.Examine (e.g. Elasticsearch, Typesense, Algolia).
            return;
        }

        RegisterFieldOptionsOnce(builder.Services, fieldOptionsType);
        RegisterExamineLuceneIndexIfNeeded(builder, indexAlias);
    }

    private static void RegisterFieldOptionsOnce(IServiceCollection services, Type fieldOptionsType)
    {
        if (services.Any(s => s.ServiceType == typeof(ExamineFieldOptionsRegisteredMarker)))
        {
            return;
        }

        services.AddSingleton<ExamineFieldOptionsRegisteredMarker>();

        var fieldType = fieldOptionsType.GetNestedType("Field", BindingFlags.Public | BindingFlags.NonPublic);
        var fieldValuesType = fieldOptionsType.Assembly.GetType(
            "Umbraco.Cms.Search.Provider.Examine.Configuration.FieldValues");
        var fieldsProp = fieldOptionsType.GetProperty("Fields");

        if (fieldType == null || fieldValuesType == null || fieldsProp == null)
        {
            return;
        }

        var propNameProp = fieldType.GetProperty("PropertyName");
        var fieldValuesProp = fieldType.GetProperty("FieldValues");
        var sortableProp = fieldType.GetProperty("Sortable");
        var facetableProp = fieldType.GetProperty("Facetable");

        if (propNameProp == null || fieldValuesProp == null || sortableProp == null || facetableProp == null)
        {
            return;
        }

        var postConfigureInterface = typeof(IPostConfigureOptions<>).MakeGenericType(fieldOptionsType);
        var postConfigureConcrete = typeof(PostConfigureOptions<>).MakeGenericType(fieldOptionsType);
        var actionType = typeof(Action<>).MakeGenericType(fieldOptionsType);

        // Build Action<FieldOptions> dynamically via strongly-typed helper method
        var configureMethod = typeof(ExamineSearchProviderRegistrationHelper)
            .GetMethod(nameof(ConfigureFieldOptionsTyped), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(fieldOptionsType);

        var actionDelegate = Delegate.CreateDelegate(actionType, configureMethod);
        var postConfigureInstance = Activator.CreateInstance(
            postConfigureConcrete,
            Options.DefaultName,
            actionDelegate);

        if (postConfigureInstance != null)
        {
            services.AddSingleton(postConfigureInterface, postConfigureInstance);
        }
    }

    private static void ConfigureFieldOptionsTyped<TFieldOptions>(TFieldOptions options)
        where TFieldOptions : class
    {
        var fieldOptionsType = typeof(TFieldOptions);
        var fieldType = fieldOptionsType.GetNestedType("Field", BindingFlags.Public | BindingFlags.NonPublic);
        var fieldValuesType = fieldOptionsType.Assembly.GetType(
            "Umbraco.Cms.Search.Provider.Examine.Configuration.FieldValues");
        var fieldsProp = fieldOptionsType.GetProperty("Fields");

        if (fieldType == null || fieldValuesType == null || fieldsProp == null)
        {
            return;
        }

        var propNameProp = fieldType.GetProperty("PropertyName")!;
        var fieldValuesProp = fieldType.GetProperty("FieldValues")!;
        var sortableProp = fieldType.GetProperty("Sortable")!;
        var facetableProp = fieldType.GetProperty("Facetable")!;

        var existingArray = fieldsProp.GetValue(options) as Array;
        var merged = new List<object>();
        var existingKeys = new HashSet<(string PropertyName, string FieldValue)>(
            EqualityComparer<(string, string)>.Default);

        if (existingArray != null)
        {
            foreach (var item in existingArray)
            {
                if (item == null)
                {
                    continue;
                }

                merged.Add(item);
                var existingName = propNameProp.GetValue(item)?.ToString() ?? string.Empty;
                var existingVal = fieldValuesProp.GetValue(item)?.ToString() ?? string.Empty;
                existingKeys.Add((existingName.ToLowerInvariant(), existingVal));
            }
        }

        foreach (var spec in MerchelloFieldSpecs)
        {
            var key = (spec.PropertyName.ToLowerInvariant(), spec.FieldValuesEnumName);
            if (existingKeys.Contains(key))
            {
                continue;
            }

            if (!Enum.TryParse(fieldValuesType, spec.FieldValuesEnumName, ignoreCase: true, out var enumVal))
            {
                continue;
            }

            var fieldInstance = Activator.CreateInstance(fieldType);
            if (fieldInstance == null)
            {
                continue;
            }

            propNameProp.SetValue(fieldInstance, spec.PropertyName);
            fieldValuesProp.SetValue(fieldInstance, enumVal);
            sortableProp.SetValue(fieldInstance, spec.Sortable);
            facetableProp.SetValue(fieldInstance, spec.Facetable);
            merged.Add(fieldInstance);
            existingKeys.Add(key);
        }

        var typedArray = Array.CreateInstance(fieldType, merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            typedArray.SetValue(merged[i], i);
        }

        fieldsProp.SetValue(options, typedArray);
    }

    private static void RegisterExamineLuceneIndexIfNeeded(IUmbracoBuilder builder, string indexAlias)
    {
        if (string.IsNullOrWhiteSpace(indexAlias))
        {
            return;
        }

        var normalizedAlias = indexAlias.Trim();
        var tracker = builder.Services
            .FirstOrDefault(s => s.ServiceType == typeof(ExamineRegisteredAliases))
            ?.ImplementationInstance as ExamineRegisteredAliases;

        if (tracker == null)
        {
            tracker = new ExamineRegisteredAliases();
            builder.Services.AddSingleton(tracker);
        }

        if (!tracker.Aliases.Add(normalizedAlias))
        {
            return;
        }

        var examineExtensionsType = Type.GetType("Examine.ServicesCollectionExtensions, Examine.Lucene", throwOnError: false);
        var luceneIndexType = Type.GetType("Examine.Lucene.Providers.LuceneIndex, Examine.Lucene", throwOnError: false);
        var directoryFactoryType = Type.GetType(
            "Umbraco.Cms.Search.Provider.Examine.Lucene.ConfigurationEnabledDirectoryFactory, Umbraco.Cms.Search.Provider.Examine",
            throwOnError: false)
            ?? Type.GetType(
                "Umbraco.Cms.Infrastructure.Examine.ConfigurationEnabledDirectoryFactory, Umbraco.Infrastructure",
                throwOnError: false);
        var luceneIndexOptionsType = Type.GetType("Examine.Lucene.LuceneDirectoryIndexOptions, Examine.Lucene", throwOnError: false);

        if (examineExtensionsType == null || luceneIndexType == null || luceneIndexOptionsType == null)
        {
            return;
        }

        // Fall back to Examine's built-in FileSystemDirectoryFactory in minimal test containers without Umbraco.Infrastructure
        directoryFactoryType ??= Type.GetType(
            "Examine.Lucene.Directories.FileSystemDirectoryFactory, Examine.Lucene",
            throwOnError: false);
        if (directoryFactoryType == null)
        {
            return;
        }

        var addIndexMethod = examineExtensionsType
            .GetMethods(BindingFlags.Static | BindingFlags.Public)
            .FirstOrDefault(m =>
                m.Name == "AddExamineLuceneIndex" &&
                m.IsGenericMethodDefinition &&
                m.GetGenericArguments().Length == 2 &&
                m.GetParameters().Length == 3 &&
                m.GetParameters()[0].ParameterType == typeof(IServiceCollection) &&
                m.GetParameters()[1].ParameterType == typeof(string));

        if (addIndexMethod == null)
        {
            return;
        }

        var closedMethod = addIndexMethod.MakeGenericMethod(luceneIndexType, directoryFactoryType);
        var configureParamType = closedMethod.GetParameters()[2].ParameterType;
        var noopMethod = typeof(ExamineSearchProviderRegistrationHelper)
            .GetMethod(nameof(NoopConfigure), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(luceneIndexOptionsType);
        var noopDelegate = Delegate.CreateDelegate(configureParamType, noopMethod);

        var zeroDowntime = false;
        try
        {
            zeroDowntime = builder.Config?
                .GetSection("Umbraco:CMS:Search:Examine")
                .GetValue<bool>("ZeroDowntimeIndexing") ?? false;
        }
        catch
        {
            // Minimal test mocks without IConfiguration behave as ZeroDowntimeIndexing = false
        }

        if (zeroDowntime)
        {
            closedMethod.Invoke(null, [builder.Services, $"{normalizedAlias}_a", noopDelegate]);
            closedMethod.Invoke(null, [builder.Services, $"{normalizedAlias}_b", noopDelegate]);
        }
        else
        {
            closedMethod.Invoke(null, [builder.Services, normalizedAlias, noopDelegate]);
        }
    }

    private static void NoopConfigure<TOptions>(TOptions _)
    {
    }
}
