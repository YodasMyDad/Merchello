using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Markets.Services.Interfaces;

public interface IMarketService
{
    Task<List<Market>> GetMarketsAsync(bool includeInactive = true, CancellationToken ct = default);

    Task<Market?> GetMarketByIdAsync(Guid id, CancellationToken ct = default);

    Task<Market?> ResolveMarketForCountryAsync(string? countryCode, CancellationToken ct = default);

    Task<CrudResult<Market>> CreateMarketAsync(CreateMarketDto dto, CancellationToken ct = default);

    Task<CrudResult<Market>> UpdateMarketAsync(Guid id, UpdateMarketDto dto, CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteMarketAsync(Guid id, CancellationToken ct = default);
}
