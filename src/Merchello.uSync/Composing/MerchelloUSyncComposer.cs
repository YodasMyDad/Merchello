using Merchello.Core.Shared.Reflection;
using Merchello.uSync.Handlers;
using Merchello.uSync.HealthChecks;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;
using uSync.BackOffice;

namespace Merchello.uSync.Composing;

/// <summary>
/// Auto-registers <c>Umbraco.Community.Merchello.uSync</c> when installed alongside Merchello and uSync (P6.1).
/// </summary>
/// <remarks>
/// Runs before uSync's own composer, so that Merchello's results are in the list before uSync's other handlers of the
/// same notification (history, webhooks) read it, and so that Merchello knows about the start before uSync imports.
/// </remarks>
[ComposeBefore(typeof(uSyncBackOfficeComposer))]
public sealed class MerchelloUSyncComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.Configure<MerchelloUSyncOptions>(
            builder.Config.GetSection(MerchelloUSyncOptions.SectionName));
        builder.Services.AddScoped<IMerchelloUSyncService, MerchelloUSyncService>();
        builder.Services.AddScoped<MerchelloUSyncSetupDetector>();
        builder.Services.AddSingleton<MerchelloUSyncImportStatus>();
        AssemblyManager.AddAssembly(typeof(MerchelloUSyncHealthCheck).Assembly);
        builder.AddNotificationAsyncHandler<uSyncExportCompletedNotification, MerchelloUSyncLifecycleHandler>();
        builder.AddNotificationAsyncHandler<uSyncReportCompletedNotification, MerchelloUSyncLifecycleHandler>();
        builder.AddNotificationAsyncHandler<uSyncImportCompletedNotification, MerchelloUSyncLifecycleHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, MerchelloUSyncLifecycleHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, MerchelloUSyncLifecycleHandler>();
    }
}
