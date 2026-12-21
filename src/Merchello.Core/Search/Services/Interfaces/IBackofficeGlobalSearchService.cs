using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Services.Parameters;

namespace Merchello.Core.Search.Services.Interfaces;

/// <summary>
/// Executes RBAC- and store-scoped cross-entity backoffice search for Umbraco's Global Search modal.
/// </summary>
public interface IBackofficeGlobalSearchService
{
    /// <summary>
    /// Searches permitted Merchello backoffice domains (products/SKUs, orders/invoices,
    /// customers, discounts, draft orders) within the active <c>IStoreContext</c>.
    /// </summary>
    Task<BackofficeGlobalSearchResultDto> SearchAsync(
        BackofficeGlobalSearchParameters parameters,
        CancellationToken ct = default);
}
