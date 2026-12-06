using Merchello.AI.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.AI.Composing;

/// <summary>
/// Automatically wires Merchello's Umbraco.AI entity adapters and tool authorization
/// when <c>Umbraco.Community.Merchello.AI</c> is installed.
/// </summary>
public sealed class MerchelloAIComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddMerchelloAI();
    }
}
