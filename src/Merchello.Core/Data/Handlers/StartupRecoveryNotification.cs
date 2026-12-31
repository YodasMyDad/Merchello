using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Data.Handlers;

/// <summary>
/// The start-up pass that <see cref="StartupRecoveryJob"/> repeats on a site that already answers requests. Every step
/// treats it as an ordinary start-up pass, but requests are not held back while it migrates: the pages that work without
/// Merchello's tables, the Backoffice first of all, must stay reachable.
/// </summary>
internal sealed class StartupRecoveryNotification() : UmbracoApplicationStartedNotification(isRestarting: false);
