using Merchello.Core.Email.Models;

namespace Merchello.Core.Email.Services.Interfaces;

/// <summary>
/// Composes and compiles responsive MJML emails from merchant-edited <see cref="EmailConfiguration"/>
/// custom copy fields (Heading, Body, CTA, Footer) combined with store email branding.
/// </summary>
public interface ICustomEmailCopyRenderer
{
    /// <summary>
    /// Renders an email configuration with <see cref="EmailConfiguration.UseCustomCopy"/> enabled
    /// into responsive HTML using the store's theme, branding, and optional structured topic summary.
    /// </summary>
    (string Html, IReadOnlyList<string> Warnings) Render(
        EmailConfiguration configuration,
        object emailModel,
        Type notificationType,
        EmailStoreContext store,
        EmailThemeSettings theme,
        string? resolvedSubject = null,
        string? unsubscribeUrl = null);
}
