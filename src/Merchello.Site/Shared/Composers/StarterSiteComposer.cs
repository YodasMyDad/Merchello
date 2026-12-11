using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Site.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Site.Shared.Composers;

public class StarterSiteComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddSingleton<StarterProductMediaSyncService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StarterProductMediaSyncService>());
        builder.Services.AddScoped<IStarterSiteSetupContributor, StarterSiteSetupContributor>();
    }
}
