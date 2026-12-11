using Merchello.Core.Settings.Dtos;

namespace Merchello.Core.Settings.Services.Interfaces;

/// <summary>
/// Optional extension point implemented by a starter site (such as the Merchello Starter Site template)
/// so Merchello's setup wizard and Getting Started checklist can detect it, tailor onboarding steps,
/// and run one-click storefront content installation without coupling Merchello.Core to uSync or starter views.
/// </summary>
public interface IStarterSiteSetupContributor
{
    /// <summary>
    /// Inspects whether this starter kit is present in the site and whether its content has already been installed.
    /// Return <c>null</c> if starter files are no longer present.
    /// </summary>
    Task<StarterKitSetupStatusDto?> GetStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Installs the starter storefront content and media idempotently.
    /// Called after store settings and optional sample data seeding complete.
    /// </summary>
    Task<InstallStarterKitResultDto> InstallAsync(CancellationToken ct = default);
}
