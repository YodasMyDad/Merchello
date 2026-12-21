using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Seo.Services.Interfaces;

/// <summary>
/// Manages product URL change history flags, explicit merchant-activated 301/302 redirects,
/// chain flattening, loop protection, CSV import/export, and O(1) cached runtime redirect lookups.
/// </summary>
public interface IUrlRedirectService
{
    /// <summary>
    /// Resolves an active redirect for an incoming storefront request path using a per-store cached lookup map.
    /// </summary>
    Task<ResolvedUrlRedirect?> ResolveRedirectAsync(
        ResolveUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries active redirects scoped to the current store.
    /// </summary>
    Task<UrlRedirectPageDto> QueryRedirectsAsync(
        UrlRedirectQueryParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a single redirect by ID, enforcing store scope.
    /// </summary>
    Task<UrlRedirectDto?> GetRedirectByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a manual or history-sourced redirect with validation, loop prevention, and chain flattening.
    /// </summary>
    Task<CrudResult<UrlRedirectDto>> CreateRedirectAsync(
        CreateUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing redirect with validation, loop prevention, and chain flattening.
    /// </summary>
    Task<CrudResult<UrlRedirectDto>> UpdateRedirectAsync(
        UpdateUrlRedirectParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a redirect and updates any linked <see cref="ProductUrlHistory"/> entries cleanly.
    /// </summary>
    Task<CrudResult<bool>> DeleteRedirectAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Imports redirect rules from an RFC 4180 CSV stream (<c>sourcePath,targetPath,statusCode,culture</c>).
    /// </summary>
    Task<CrudResult<UrlRedirectCsvImportResultDto>> ImportRedirectsCsvAsync(
        ImportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Exports store-scoped redirects as a formula-safe UTF-8 BOM CSV file.
    /// </summary>
    Task<byte[]> ExportRedirectsCsvAsync(
        ExportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Exports product URL change history rows as a formula-safe UTF-8 BOM CSV file
    /// (suitable for handing off to Cloudflare, IIS, or external redirect tools).
    /// </summary>
    Task<byte[]> ExportUrlHistoryCsvAsync(
        ExportUrlRedirectsCsvParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records an immutable URL/slug change history entry for a product (never auto-creates a 301 redirect).
    /// </summary>
    Task<CrudResult<ProductUrlHistoryItemDto>> RecordProductUrlChangeAsync(
        RecordProductUrlChangeParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the full URL/slug change history for a single product root.
    /// </summary>
    Task<List<ProductUrlHistoryItemDto>> GetProductUrlHistoryAsync(
        GetProductUrlHistoryParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries URL/slug change history across products accessible to the current store.
    /// </summary>
    Task<ProductUrlHistoryPageDto> QueryUrlHistoryAsync(
        GetPendingUrlChangesParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Batch-counts pending URL changes per <c>ProductRootId</c> in a single query (zero N+1).
    /// </summary>
    Task<Dictionary<Guid, int>> GetPendingUrlChangeCountsByProductAsync(
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a single history entry (or all pending entries for a product) as dismissed, clearing the warning flag.
    /// </summary>
    Task<CrudResult<int>> DismissProductUrlChangeAsync(
        DismissProductUrlChangeParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly activates a 301/302 redirect for a recorded URL change history entry.
    /// </summary>
    Task<CrudResult<UrlRedirectDto>> ActivateRedirectFromHistoryAsync(
        ActivateRedirectFromHistoryParameters parameters,
        CancellationToken cancellationToken = default);
}
