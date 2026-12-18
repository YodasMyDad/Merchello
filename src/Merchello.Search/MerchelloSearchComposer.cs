using Merchello.Core.Shared.Reflection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Search;

/// <summary>
/// Auto-discovers <see cref="UmbracoSearchProvider"/> for Merchello's <c>ISearchProviderManager</c>
/// and registers the default <c>Merchello_Products</c> index with Umbraco Search when installed.
/// </summary>
public sealed class MerchelloSearchComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        AssemblyManager.AddAssembly(typeof(UmbracoSearchProvider).Assembly);
        builder.AddMerchelloSearch();
    }
}
