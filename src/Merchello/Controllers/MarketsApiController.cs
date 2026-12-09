using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for Markets and Fixed Multi-Currency / Member-Tier Price Lists (P4.2).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class MarketsApiController(
    IMarketService marketService,
    IPriceListService priceListService,
    IProductService? productService = null) : MerchelloApiControllerBase
{
    [HttpGet("markets")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<MarketDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMarkets([FromQuery] bool includeInactive = true, CancellationToken ct = default)
    {
        var items = await marketService.GetMarketsAsync(includeInactive, ct);
        return Ok(items.Select(MapMarket).ToList());
    }

    [HttpGet("markets/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<MarketDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMarket(Guid id, CancellationToken ct = default)
    {
        var item = await marketService.GetMarketByIdAsync(id, ct);
        return item == null ? NotFound() : Ok(MapMarket(item));
    }

    [HttpPost("markets")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<MarketDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateMarket([FromBody] CreateMarketDto dto, CancellationToken ct = default)
    {
        var result = await marketService.CreateMarketAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        var mapped = MapMarket(result.ResultObject!);
        return Created($"/umbraco/api/v1/markets/{mapped.Id}", mapped);
    }

    [HttpPut("markets/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<MarketDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateMarket(Guid id, [FromBody] UpdateMarketDto dto, CancellationToken ct = default)
    {
        var result = await marketService.UpdateMarketAsync(id, dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(MapMarket(result.ResultObject!));
    }

    [HttpDelete("markets/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeleteMarket(Guid id, CancellationToken ct = default)
    {
        var result = await marketService.DeleteMarketAsync(id, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpGet("price-lists")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<PriceListDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPriceLists([FromQuery] bool includeInactive = true, CancellationToken ct = default)
    {
        var items = await priceListService.GetPriceListsAsync(includeInactive, ct);
        var lookups = await LoadEntryVariantLookupsAsync(items.SelectMany(pl => pl.Entries ?? []), ct);
        return Ok(items.Select(pl => MapPriceList(pl, lookups)).ToList());
    }

    [HttpGet("price-lists/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<PriceListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPriceList(Guid id, CancellationToken ct = default)
    {
        var item = await priceListService.GetPriceListByIdAsync(id, ct);
        if (item == null)
        {
            return NotFound();
        }

        var lookups = await LoadEntryVariantLookupsAsync(item.Entries ?? [], ct);
        return Ok(MapPriceList(item, lookups));
    }

    [HttpPost("price-lists")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<PriceListDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreatePriceList([FromBody] CreatePriceListDto dto, CancellationToken ct = default)
    {
        var result = await priceListService.CreatePriceListAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        var mapped = MapPriceList(result.ResultObject!);
        return Created($"/umbraco/api/v1/price-lists/{mapped.Id}", mapped);
    }

    [HttpPut("price-lists/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<PriceListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdatePriceList(Guid id, [FromBody] UpdatePriceListDto dto, CancellationToken ct = default)
    {
        var result = await priceListService.UpdatePriceListAsync(id, dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        var lookups = await LoadEntryVariantLookupsAsync(result.ResultObject!.Entries ?? [], ct);
        return Ok(MapPriceList(result.ResultObject!, lookups));
    }

    [HttpDelete("price-lists/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeletePriceList(Guid id, CancellationToken ct = default)
    {
        var result = await priceListService.DeletePriceListAsync(id, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpPut("price-lists/{id:guid}/entries")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<List<PriceListEntryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpsertPriceListEntries(
        Guid id,
        [FromBody] List<UpsertPriceListEntryDto> entries,
        CancellationToken ct = default)
    {
        var result = await priceListService.UpsertEntriesAsync(id, entries ?? [], ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        var lookups = await LoadEntryVariantLookupsAsync(result.ResultObject!, ct);
        return Ok(result.ResultObject!.Select(e => MapEntry(e, lookups)).ToList());
    }

    [HttpDelete("price-lists/{id:guid}/entries/{entryId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeletePriceListEntry(Guid id, Guid entryId, CancellationToken ct = default)
    {
        var result = await priceListService.DeleteEntryAsync(id, entryId, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    private static MarketDto MapMarket(Market m) =>
        new()
        {
            Id = m.Id,
            StoreId = m.StoreId,
            Name = m.Name,
            Alias = m.Alias,
            CurrencyCode = m.CurrencyCode,
            DefaultCulture = m.DefaultCulture,
            PricesIncludeTax = m.PricesIncludeTax,
            ShippingPricesIncludeTax = m.ShippingPricesIncludeTax,
            PercentageAdjustment = m.PercentageAdjustment,
            RoundingRule = m.RoundingRule,
            IsDefault = m.IsDefault,
            IsActive = m.IsActive,
            SortOrder = m.SortOrder,
            CountryCodes = m.Countries?.Select(c => c.CountryCode).OrderBy(c => c).ToList() ?? [],
            DateCreatedUtc = m.DateCreatedUtc,
            DateUpdatedUtc = m.DateUpdatedUtc
        };

    private async Task<Dictionary<Guid, VariantLookupDto>> LoadEntryVariantLookupsAsync(
        IEnumerable<PriceListEntry> entries,
        CancellationToken ct)
    {
        if (productService == null)
        {
            return [];
        }

        var productIds = entries.Select(e => e.ProductId).Distinct().ToList();
        if (productIds.Count == 0)
        {
            return [];
        }

        var lookups = await productService.GetVariantLookupsAsync(productIds, ct);
        Dictionary<Guid, VariantLookupDto> byId = [];
        foreach (var lookup in lookups)
        {
            if (lookup.Found)
            {
                byId.TryAdd(lookup.Id, lookup);
            }
        }

        return byId;
    }

    private static PriceListDto MapPriceList(
        PriceList pl,
        IReadOnlyDictionary<Guid, VariantLookupDto>? variantLookups = null) =>
        new()
        {
            Id = pl.Id,
            StoreId = pl.StoreId,
            Name = pl.Name,
            Alias = pl.Alias,
            CurrencyCode = pl.CurrencyCode,
            PricesIncludeTax = pl.PricesIncludeTax,
            Priority = pl.Priority,
            IsActive = pl.IsActive,
            StartsAtUtc = pl.StartsAtUtc,
            EndsAtUtc = pl.EndsAtUtc,
            Assignments = pl.Assignments?.Select(a => new PriceListAssignmentDto
            {
                Id = a.Id,
                AssignmentType = a.AssignmentType,
                MarketId = a.MarketId,
                CustomerSegmentId = a.CustomerSegmentId,
                MemberGroupKey = a.MemberGroupKey,
                MemberGroupName = a.MemberGroupName
            }).ToList() ?? [],
            Entries = pl.Entries?.Select(e => MapEntry(e, variantLookups)).ToList() ?? [],
            DateCreatedUtc = pl.DateCreatedUtc,
            DateUpdatedUtc = pl.DateUpdatedUtc
        };

    private static PriceListEntryDto MapEntry(
        PriceListEntry e,
        IReadOnlyDictionary<Guid, VariantLookupDto>? variantLookups = null)
    {
        string? productName = null;
        string? productSku = null;
        if (variantLookups != null && variantLookups.TryGetValue(e.ProductId, out var lookup))
        {
            productName = !string.IsNullOrWhiteSpace(lookup.RootName) &&
                          !string.IsNullOrWhiteSpace(lookup.Name) &&
                          !string.Equals(lookup.RootName, lookup.Name, StringComparison.OrdinalIgnoreCase)
                ? $"{lookup.RootName} — {lookup.Name}"
                : (lookup.RootName ?? lookup.Name);
            productSku = lookup.Sku;
        }

        return new PriceListEntryDto
        {
            Id = e.Id,
            PriceListId = e.PriceListId,
            ProductId = e.ProductId,
            ProductName = productName,
            ProductSku = productSku,
            CurrencyCode = e.CurrencyCode,
            Price = e.Price,
            CompareAtPrice = e.CompareAtPrice,
            MinQuantity = e.MinQuantity,
            PricesIncludeTax = e.PricesIncludeTax
        };
    }
}
