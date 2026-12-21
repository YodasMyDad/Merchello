using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.AI.Extensions;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.AI.DependencyInjection;

/// <summary>
/// Extension methods for registering Merchello's native Umbraco.AI integration.
/// </summary>
public static class MerchelloAIBuilderExtensions
{
    /// <summary>
    /// Registers Merchello backend <see cref="Umbraco.AI.Core.EntityAdapter.IAIEntityAdapter"/> implementations
    /// and AI tool authorization services. Tools, scopes, and knowledge sets are automatically discovered
    /// by Umbraco.AI via <see cref="Umbraco.Cms.Core.Composing.IDiscoverable"/>.
    /// </summary>
    public static IUmbracoBuilder AddMerchelloAI(this IUmbracoBuilder builder)
    {
        if (builder.Services.Any(s => s.ServiceType == typeof(MerchelloAIRegistrationMarker)))
        {
            return builder;
        }

        builder.Services.AddSingleton<MerchelloAIRegistrationMarker>();
        builder.Services.TryAddScoped<IMerchelloAIToolAuthorizer, MerchelloAIToolAuthorizer>();

        builder.AIEntityAdapters()
            .Add<MerchelloProductEntityAdapter>()
            .Add<MerchelloOrderEntityAdapter>()
            .Add<MerchelloReturnEntityAdapter>()
            .Add<MerchelloSubscriptionEntityAdapter>()
            .Add<MerchelloCustomerEntityAdapter>()
            .Add<MerchelloDiscountEntityAdapter>()
            .Add<MerchelloEmailEntityAdapter>()
            .Add<MerchelloUpsellEntityAdapter>();

        return builder;
    }

    private sealed class MerchelloAIRegistrationMarker;
}
