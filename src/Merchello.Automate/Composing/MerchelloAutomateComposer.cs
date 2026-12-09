using Merchello.Automate.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Automate.Composing;

/// <summary>
/// Automatically wires Merchello's Umbraco Automate integration when
/// <c>Umbraco.Community.Merchello.Automate</c> is installed.
/// </summary>
public sealed class MerchelloAutomateComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddMerchelloAutomate();
    }
}
