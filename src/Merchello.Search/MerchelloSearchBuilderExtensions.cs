using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Search.Core.Configuration;
using Umbraco.Cms.Search.Core.Services;

namespace Merchello.Search;

/// <summary>
/// Builder extensions for registering <c>Umbraco.Community.Merchello.Search</c> with Umbraco Search.
/// </summary>
public static class MerchelloSearchBuilderExtensions
{
    private sealed class MerchelloSearchRegistrationMarker;

    /// <summary>
    /// Registers Merchello's <see cref="UmbracoSearchProvider"/> and configures the default
    /// <c>Merchello_Products</c> content index in Umbraco's <see cref="IndexOptions"/>.
    /// Safe to call multiple times; custom configuration delegates are applied cumulatively.
    /// </summary>
    public static IUmbracoBuilder AddMerchelloSearch(
        this IUmbracoBuilder builder,
        Action<MerchelloSearchOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AssemblyManager.AddAssembly(typeof(UmbracoSearchProvider).Assembly);

        var previewOptions = new MerchelloSearchOptions();
        if (configure != null)
        {
            builder.Services.Configure(configure);
            configure(previewOptions);
        }

        if (previewOptions.AutoRegisterContentIndex)
        {
            var resolvedAlias = string.IsNullOrWhiteSpace(previewOptions.IndexAlias)
                ? MerchelloSearchConstants.DefaultIndexAlias
                : previewOptions.IndexAlias.Trim();

            ExamineSearchProviderRegistrationHelper.TryConfigureExamine(builder, resolvedAlias);
        }

        if (builder.Services.Any(s => s.ServiceType == typeof(MerchelloSearchRegistrationMarker)))
        {
            return builder;
        }

        builder.Services.AddSingleton<MerchelloSearchRegistrationMarker>();
        builder.Services.TryAddSingleton<MerchelloProductIndexDocumentBuilder>();
        builder.Services.TryAddSingleton<MerchelloProductContentChangeStrategy>();

        builder.Services.AddSingleton<IPostConfigureOptions<IndexOptions>>(sp =>
            new PostConfigureOptions<IndexOptions>(
                Options.DefaultName,
                indexOptions =>
                {
                    var searchOptions = sp.GetService<IOptions<MerchelloSearchOptions>>()?.Value
                        ?? new MerchelloSearchOptions();

                    if (!searchOptions.AutoRegisterContentIndex)
                    {
                        return;
                    }

                    var alias = string.IsNullOrWhiteSpace(searchOptions.IndexAlias)
                        ? MerchelloSearchConstants.DefaultIndexAlias
                        : searchOptions.IndexAlias.Trim();

                    indexOptions.RegisterContentIndex<IIndexer, ISearcher, MerchelloProductContentChangeStrategy>(
                        alias,
                        UmbracoObjectTypes.Unknown);
                }));

        return builder;
    }
}
