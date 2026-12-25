using Merchello.Site.Category.Services;
using Umbraco.Cms.Core.Composing;

namespace Merchello.Site.Category.Composers;

public class CategoryComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder) => builder.Services.AddScoped<CategoryPriceService>();
}
