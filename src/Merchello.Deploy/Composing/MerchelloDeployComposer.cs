using Merchello.Deploy.Connectors;
using Merchello.Deploy.Connectors.Interfaces;
using Merchello.Deploy.Models;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Deploy.Composing;

/// <summary>
/// Auto-registers <c>umb://merchello-store-config/{guid}</c> UDI support and
/// <see cref="IMerchelloDeployConnector"/> on startup (P6.1).
/// </summary>
public sealed class MerchelloDeployComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        UdiParser.RegisterUdiType(MerchelloDeployConstants.StoreConfigEntityType, UdiType.GuidUdi);
        builder.Services.AddScoped<IMerchelloDeployConnector, MerchelloStoreConfigDeployConnector>();
    }
}
