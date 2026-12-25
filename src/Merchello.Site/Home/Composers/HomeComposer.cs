using Merchello.Site.Home.Services;
using Umbraco.Cms.Core.Composing;

namespace Merchello.Site.Home.Composers;

public class HomeComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder) => builder.Services.AddScoped<FeaturedProductService>();
}
