using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Services.Interfaces;

/// <summary>
/// Resolves the current actor (Backoffice user, M2M Admin API key, or System) and HTTP request metadata
/// for audit trail entries without coupling <c>Merchello.Core</c> to ASP.NET Core / Umbraco Web.
/// </summary>
public interface IAuditUserContext
{
    AuditActorContext GetCurrentActor();
}
