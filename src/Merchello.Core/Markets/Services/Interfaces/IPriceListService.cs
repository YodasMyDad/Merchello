using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Markets.Services.Interfaces;

public interface IPriceListService
{
    Task<List<PriceList>> GetPriceListsAsync(bool includeInactive = true, CancellationToken ct = default);

    Task<PriceList?> GetPriceListByIdAsync(Guid id, CancellationToken ct = default);

    Task<CrudResult<PriceList>> CreatePriceListAsync(CreatePriceListDto dto, CancellationToken ct = default);

    Task<CrudResult<PriceList>> UpdatePriceListAsync(Guid id, UpdatePriceListDto dto, CancellationToken ct = default);

    Task<CrudResult<bool>> DeletePriceListAsync(Guid id, CancellationToken ct = default);

    Task<CrudResult<List<PriceListEntry>>> UpsertEntriesAsync(
        Guid priceListId,
        List<UpsertPriceListEntryDto> entries,
        CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteEntryAsync(Guid priceListId, Guid entryId, CancellationToken ct = default);
}
