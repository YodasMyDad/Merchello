using Merchello.Authorization;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Services;

/// <summary>
/// Web implementation of <see cref="IAuditUserContext"/> resolving the active Umbraco Backoffice user,
/// scoped M2M Admin API key, or System actor alongside request IP, User-Agent, source classification,
/// and per-request correlation ID.
/// </summary>
public sealed class AuditUserContext(
    IHttpContextAccessor httpContextAccessor,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IAuthorizationHelper? authorizationHelper = null) : IAuditUserContext
{
    private const string CorrelationIdItemKey = "Merchello.Audit.CorrelationId";

    public AuditActorContext GetCurrentActor()
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null)
        {
            return new AuditActorContext(
                UserId: null,
                UserName: "System",
                UserEmail: null,
                IpAddress: null,
                UserAgent: null,
                CorrelationId: null,
                Source: "System");
        }

        var correlationId = GetOrCreateCorrelationId(httpContext);
        var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString();
        var userAgent = httpContext.Request.Headers.UserAgent.FirstOrDefault();
        var path = httpContext.Request.Path.Value ?? string.Empty;

        // 1. M2M Admin API key principal
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(httpContext.User))
        {
            return new AuditActorContext(
                UserId: null,
                UserName: CommerceApiKeyPrincipalHelper.GetActorDisplayName(httpContext.User) ?? "API Key",
                UserEmail: null,
                IpAddress: ipAddress,
                UserAgent: userAgent,
                CorrelationId: correlationId,
                Source: "API");
        }

        // 2. Umbraco Backoffice user
        var currentUser = GlobalResourceAuthorizationHelper.GetCurrentBackOfficeUser(
            backOfficeSecurityAccessor,
            authorizationHelper,
            httpContext.User);
        if (currentUser != null)
        {
            var userName = !string.IsNullOrWhiteSpace(currentUser.Name)
                ? currentUser.Name
                : (!string.IsNullOrWhiteSpace(currentUser.Username) ? currentUser.Username : currentUser.Key.ToString("N"));
            return new AuditActorContext(
                UserId: currentUser.Key,
                UserName: userName,
                UserEmail: currentUser.Email,
                IpAddress: ipAddress,
                UserAgent: userAgent,
                CorrelationId: correlationId,
                Source: ClassifySource(path, hasBackofficeUser: true));
        }

        // 3. Storefront / Webhook / API / System fallback
        var identityName = httpContext.User?.Identity?.IsAuthenticated == true
            ? httpContext.User.Identity.Name
            : null;
        return new AuditActorContext(
            UserId: null,
            UserName: !string.IsNullOrWhiteSpace(identityName) ? identityName : "System",
            UserEmail: null,
            IpAddress: ipAddress,
            UserAgent: userAgent,
            CorrelationId: correlationId,
            Source: ClassifySource(path, hasBackofficeUser: false));
    }

    private static Guid GetOrCreateCorrelationId(HttpContext context)
    {
        if (context.Items.TryGetValue(CorrelationIdItemKey, out var existing) && existing is Guid existingGuid)
        {
            return existingGuid;
        }

        var headerVal = context.Request.Headers["X-Correlation-ID"].FirstOrDefault();
        var correlationId = !string.IsNullOrWhiteSpace(headerVal) && Guid.TryParse(headerVal, out var parsed)
            ? parsed
            : Guid.NewGuid();
        context.Items[CorrelationIdItemKey] = correlationId;
        return correlationId;
    }

    private static string ClassifySource(string path, bool hasBackofficeUser)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return hasBackofficeUser ? "Backoffice" : "System";
        }

        if (path.StartsWith("/umbraco/merchello/webhooks/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/webhooks/", StringComparison.OrdinalIgnoreCase))
        {
            return "Webhook";
        }

        if (path.StartsWith("/merchello/mcp", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/merchello/oauth", StringComparison.OrdinalIgnoreCase))
        {
            return "mcp";
        }

        if (path.StartsWith("/umbraco/backoffice", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/api/", StringComparison.OrdinalIgnoreCase))
        {
            return "Backoffice";
        }

        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return "API";
        }

        return hasBackofficeUser ? "Backoffice" : "Storefront";
    }
}
