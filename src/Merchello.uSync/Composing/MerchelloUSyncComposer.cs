using Merchello.uSync.Handlers;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using uSync.BackOffice;

namespace Merchello.uSync.Composing;

/// <summary>
/// Auto-registers <c>Umbraco.Community.Merchello.uSync</c> when installed alongside Merchello and uSync (P6.1).
/// </summary>
public sealed class MerchelloUSyncComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.Configure<MerchelloUSyncOptions>(
            builder.Config.GetSection(MerchelloUSyncOptions.SectionName));
        builder.Services.AddScoped<IMerchelloUSyncService, MerchelloUSyncService>();
        builder.AddNotificationAsyncHandler<uSyncExportCompletedNotification, MerchelloUSyncLifecycleHandler>();
        builder.AddNotificationAsyncHandler<uSyncImportCompletedNotification, MerchelloUSyncLifecycleHandler>();
    }
}
