using Merchello.Core.Markets.Dtos;

namespace Merchello.Core.DataSync.Services.Processors;

internal sealed record ProductMarketPriceUpdate(Guid PriceListId, UpsertPriceListEntryDto Entry);
