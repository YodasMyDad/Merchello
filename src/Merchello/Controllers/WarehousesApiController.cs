using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class WarehousesApiController(
    IWarehouseService warehouseService,
    ISupplierService supplierService,
    ILocationsService locationsService,
    IShippingService shippingService,
    IProductService productService,
    IFtpClientFactory ftpClientFactory,
    AddressFactory addressFactory,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();

    private Task<bool> CanMutateGlobalSuppliersAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);
    #region Warehouses

    /// <summary>
    /// Get all warehouses with summary data
    /// </summary>
    [HttpGet("warehouses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<WarehouseListDto>>(StatusCodes.Status200OK)]
    public async Task<List<WarehouseListDto>> GetWarehouses([FromQuery] int maxResults = 1000, CancellationToken ct = default)
    {
        var warehouses = await warehouseService.GetWarehouseListAsync(ct);
        return warehouses.Take(maxResults).ToList();
    }

    /// <summary>
    /// Get warehouse by ID with full detail including service regions
    /// </summary>
    [HttpGet("warehouses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<WarehouseDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWarehouse(Guid id, CancellationToken ct)
    {
        var warehouse = await warehouseService.GetWarehouseDetailAsync(id, ct);
        return warehouse == null ? NotFound() : Ok(warehouse);
    }

    /// <summary>
    /// Create a new warehouse
    /// </summary>
    [HttpPost("warehouses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<WarehouseDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateWarehouse([FromBody] CreateWarehouseDto dto, CancellationToken ct)
    {
        var parameters = new CreateWarehouseParameters
        {
            Name = dto.Name,
            Code = dto.Code,
            SupplierId = dto.SupplierId,
            FulfilmentProviderConfigurationId = dto.FulfilmentProviderConfigurationId,
            Address = dto.Address != null ? MapAddressFromDto(dto.Address) : null,
            AllowLocalPickup = dto.AllowLocalPickup,
            PickupInstructions = dto.PickupInstructions,
            ExpectedReadyTimeLabel = dto.ExpectedReadyTimeLabel,
            PickupOperatingHours = dto.PickupOperatingHours
        };

        var result = await warehouseService.CreateWarehouse(parameters, ct);
        if (CrudError(result) is { } error) return error;

        var detail = await warehouseService.GetWarehouseDetailAsync(result.ResultObject!.Id, ct);
        return CreatedAtAction(nameof(GetWarehouse), new { id = result.ResultObject.Id }, detail);
    }

    /// <summary>
    /// Update a warehouse
    /// </summary>
    [HttpPut("warehouses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<WarehouseDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateWarehouse(Guid id, [FromBody] UpdateWarehouseDto dto, CancellationToken ct)
    {
        var parameters = new UpdateWarehouseParameters
        {
            WarehouseId = id,
            Name = dto.Name,
            Code = dto.Code,
            SupplierId = dto.SupplierId,
            ShouldClearSupplierId = dto.ShouldClearSupplierId,
            FulfilmentProviderConfigurationId = dto.FulfilmentProviderConfigurationId,
            ShouldClearFulfilmentProviderId = dto.ShouldClearFulfilmentProviderId,
            Address = dto.Address != null ? MapAddressFromDto(dto.Address) : null,
            AllowLocalPickup = dto.AllowLocalPickup,
            PickupInstructions = dto.PickupInstructions,
            ExpectedReadyTimeLabel = dto.ExpectedReadyTimeLabel,
            PickupOperatingHours = dto.PickupOperatingHours
        };

        var result = await warehouseService.UpdateWarehouse(parameters, ct);
        if (CrudError(result) is { } error) return error;

        var detail = await warehouseService.GetWarehouseDetailAsync(id, ct);
        return Ok(detail);
    }

    /// <summary>
    /// Delete a warehouse
    /// </summary>
    [HttpDelete("warehouses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteWarehouse(Guid id, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        var result = await warehouseService.DeleteWarehouse(id, force, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Service Regions

    /// <summary>
    /// Add a service region to a warehouse
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/service-regions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ServiceRegionDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddServiceRegion(Guid warehouseId, [FromBody] CreateServiceRegionDto dto, CancellationToken ct)
    {
        var result = await warehouseService.AddServiceRegionAsync(warehouseId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var region = result.ResultObject!;
        var regionDto = new ServiceRegionDto
        {
            Id = region.Id,
            CountryCode = region.CountryCode,
            RegionCode = region.RegionCode,
            IsExcluded = region.IsExcluded,
            RegionDisplay = BuildRegionDisplay(region.CountryCode, region.RegionCode)
        };

        return Created($"/api/v1/warehouses/{warehouseId}/service-regions/{region.Id}", regionDto);
    }

    /// <summary>
    /// Add or update multiple service regions on a warehouse in a single atomic operation
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/service-regions/batch")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ServiceRegionsBatchResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddServiceRegionsBatch(Guid warehouseId, [FromBody] CreateServiceRegionsBatchDto dto, CancellationToken ct)
    {
        var result = await warehouseService.AddServiceRegionsBatchAsync(warehouseId, dto, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Update a service region
    /// </summary>
    [HttpPut("warehouses/{warehouseId:guid}/service-regions/{regionId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ServiceRegionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateServiceRegion(Guid warehouseId, Guid regionId, [FromBody] CreateServiceRegionDto dto, CancellationToken ct)
    {
        var result = await warehouseService.UpdateServiceRegionAsync(warehouseId, regionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var region = result.ResultObject!;
        return Ok(new ServiceRegionDto
        {
            Id = region.Id,
            CountryCode = region.CountryCode,
            RegionCode = region.RegionCode,
            IsExcluded = region.IsExcluded,
            RegionDisplay = BuildRegionDisplay(region.CountryCode, region.RegionCode)
        });
    }

    /// <summary>
    /// Delete a service region
    /// </summary>
    [HttpDelete("warehouses/{warehouseId:guid}/service-regions/{regionId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteServiceRegion(Guid warehouseId, Guid regionId, CancellationToken ct)
    {
        var result = await warehouseService.DeleteServiceRegionAsync(warehouseId, regionId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Warehouse Products

    /// <summary>
    /// Get paginated products assigned to a warehouse
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<ProductPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ProductPageDto> GetWarehouseProducts(
        Guid warehouseId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var warehouse = await warehouseService.GetWarehouseByIdAsync(warehouseId, ct);
        if (warehouse == null)
        {
            if (HttpContext != null)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
            }

            return new ProductPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        var result = await productService.QueryProductsSummary(
            new ProductQueryParameters
            {
                WarehouseId = warehouseId,
                CurrentPage = page,
                AmountPerPage = pageSize,
                Search = search,
                OrderBy = ProductOrderBy.WarehousePriority
            },
            ct);

        return new ProductPageDto
        {
            Items = result.Items.ToList(),
            Page = result.PageIndex,
            PageSize = pageSize,
            TotalItems = result.TotalItems,
            TotalPages = result.TotalPages
        };
    }

    /// <summary>
    /// Add products to a warehouse
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/products")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWriteOrCatalogWrite)]
    [ProducesResponseType<int>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddProductsToWarehouse(
        Guid warehouseId,
        [FromBody] AddProductsToWarehouseDto dto,
        CancellationToken ct)
    {
        var result = await warehouseService.AddProductsToWarehouseAsync(warehouseId, dto.ProductRootIds, ct);
        if (CrudError(result) is { } error) return error;
        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Remove products from a warehouse
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/products/remove")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWriteOrCatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RemoveProductsFromWarehouse(
        Guid warehouseId,
        [FromBody] RemoveProductsFromWarehouseDto dto,
        CancellationToken ct)
    {
        var result = await warehouseService.RemoveProductsFromWarehouseAsync(warehouseId, dto.ProductRootIds, ct);
        if (CrudError(result) is { } error) return error;
        return NoContent();
    }

    #endregion

    #region Warehouse Stock & Inventory Ledger

    /// <summary>
    /// Get paginated variant inventory levels across one or all accessible warehouses in the active store.
    /// Supports both Simple Mode (single default location) and Enterprise Mode (multi-warehouse).
    /// </summary>
    [HttpGet("inventory")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<WarehouseInventoryPageDto>(StatusCodes.Status200OK)]
    public async Task<WarehouseInventoryPageDto> GetCrossLocationInventory(
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] string? search = null,
        [FromQuery] string? stockStatus = null,
        [FromQuery] bool lowStockOnly = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        return await warehouseService.GetCrossLocationInventoryPagedAsync(
            new CrossLocationInventoryQueryParameters
            {
                WarehouseId = warehouseId,
                Search = search,
                StockStatus = stockStatus,
                LowStockOnly = lowStockOnly,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    /// <summary>
    /// Get paginated immutable inventory movement history across one or all accessible warehouses.
    /// </summary>
    [HttpGet("inventory/movements")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<InventoryMovementPageDto>(StatusCodes.Status200OK)]
    public async Task<InventoryMovementPageDto> GetCrossLocationInventoryMovements(
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] Guid? productId = null,
        [FromQuery] InventoryMovementType? movementType = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        return await warehouseService.GetInventoryMovementsAsync(
            new InventoryMovementQueryParameters
            {
                WarehouseId = warehouseId,
                ProductId = productId,
                MovementType = movementType,
                Search = search,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    /// <summary>
    /// Get paginated variant inventory levels for a warehouse.
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/inventory")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<WarehouseInventoryPageDto>(StatusCodes.Status200OK)]
    public async Task<WarehouseInventoryPageDto> GetWarehouseInventory(
        Guid warehouseId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? search = null,
        [FromQuery] bool lowStockOnly = false,
        CancellationToken ct = default)
    {
        return await warehouseService.GetWarehouseInventoryPagedAsync(
            new WarehouseInventoryQueryParameters
            {
                WarehouseId = warehouseId,
                Search = search,
                LowStockOnly = lowStockOnly,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    /// <summary>
    /// Set an exact stock quantity for a product variant at a warehouse (records an immutable ledger entry).
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/stock/set")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWriteOrCatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetWarehouseStock(
        Guid warehouseId,
        [FromBody] SetWarehouseStockDto dto,
        CancellationToken ct = default)
    {
        if (dto.ProductId == Guid.Empty)
        {
            return BadRequest("ProductId is required.");
        }

        var result = await warehouseService.SetProductStock(
            new SetProductStockParameters
            {
                ProductId = dto.ProductId,
                WarehouseId = warehouseId,
                Stock = dto.Stock,
                ReorderPoint = dto.ReorderPoint,
                ReorderQuantity = dto.ReorderQuantity,
                Reason = dto.Reason,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudError(result) is { } error) return error;
        return Ok(new { success = true });
    }

    /// <summary>
    /// Adjust a product variant's stock by a positive or negative delta at a warehouse (records an immutable ledger entry).
    /// </summary>
    [HttpPost("warehouses/{warehouseId:guid}/stock/adjust")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWriteOrCatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AdjustWarehouseStock(
        Guid warehouseId,
        [FromBody] AdjustWarehouseStockDto dto,
        CancellationToken ct = default)
    {
        if (dto.ProductId == Guid.Empty)
        {
            return BadRequest("ProductId is required.");
        }

        if (dto.Adjustment == 0)
        {
            return BadRequest("Adjustment quantity cannot be zero.");
        }

        var result = await warehouseService.AdjustStock(
            new StockAdjustmentParameters
            {
                ProductId = dto.ProductId,
                WarehouseId = warehouseId,
                Adjustment = dto.Adjustment,
                Reason = dto.Reason,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudError(result) is { } error) return error;
        return Ok(new { success = true });
    }

    /// <summary>
    /// Transfer stock for a product variant between two warehouses (records paired TransferOut and TransferIn ledger entries).
    /// </summary>
    [HttpPost("warehouses/stock/transfer")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWriteOrCatalogWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TransferWarehouseStock(
        [FromBody] TransferWarehouseStockDto dto,
        CancellationToken ct = default)
    {
        if (dto.ProductId == Guid.Empty || dto.FromWarehouseId == Guid.Empty || dto.ToWarehouseId == Guid.Empty)
        {
            return BadRequest("ProductId, FromWarehouseId, and ToWarehouseId are required.");
        }

        if (dto.Quantity <= 0)
        {
            return BadRequest("Transfer quantity must be greater than zero.");
        }

        var result = await warehouseService.TransferStock(
            new TransferStockParameters
            {
                ProductId = dto.ProductId,
                FromWarehouseId = dto.FromWarehouseId,
                ToWarehouseId = dto.ToWarehouseId,
                Quantity = dto.Quantity,
                Reason = dto.Reason,
                ActorName = ResolveActorName()
            },
            ct);

        if (CrudError(result) is { } error) return error;
        return Ok(new { success = true });
    }

    /// <summary>
    /// Get paginated immutable inventory movement history for a warehouse (optionally filtered by variant or movement type).
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/stock/movements")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<InventoryMovementPageDto>(StatusCodes.Status200OK)]
    public async Task<InventoryMovementPageDto> GetWarehouseStockMovements(
        Guid warehouseId,
        [FromQuery] Guid? productId = null,
        [FromQuery] InventoryMovementType? movementType = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        return await warehouseService.GetInventoryMovementsAsync(
            new InventoryMovementQueryParameters
            {
                WarehouseId = warehouseId,
                ProductId = productId,
                MovementType = movementType,
                Search = search,
                Page = page,
                PageSize = pageSize
            },
            ct);
    }

    private string? ResolveActorName()
    {
        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        return currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;
    }

    #endregion

    #region Available Destinations

    /// <summary>
    /// Get countries that a specific warehouse can service based on its service regions.
    /// If the warehouse has no service regions, returns all countries (unrestricted).
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/available-destinations")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<DestinationDto>>(StatusCodes.Status200OK)]
    public async Task<List<DestinationDto>> GetAvailableDestinations(Guid warehouseId, CancellationToken ct)
    {
        if (await warehouseService.GetWarehouseByIdAsync(warehouseId, ct) == null)
        {
            return [];
        }

        var countries = await locationsService.GetAvailableCountriesForWarehouseAsync(
            new GetAvailableCountriesForWarehouseParameters { WarehouseId = warehouseId },
            ct);
        return countries.Select(c => new DestinationDto { Code = c.Code, Name = c.Name }).ToList();
    }

    /// <summary>
    /// Get regions (states/provinces) that a specific warehouse can service for a given country.
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/available-destinations/{countryCode}/regions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<RegionDto>>(StatusCodes.Status200OK)]
    public async Task<List<RegionDto>> GetAvailableRegions(Guid warehouseId, string countryCode, CancellationToken ct)
    {
        if (await warehouseService.GetWarehouseByIdAsync(warehouseId, ct) == null)
        {
            return [];
        }

        var regions = await locationsService.GetAvailableRegionsForWarehouseAsync(
            new GetAvailableRegionsForWarehouseParameters
            {
                WarehouseId = warehouseId,
                CountryCode = countryCode
            },
            ct);
        return regions.Select(r => new RegionDto { RegionCode = r.RegionCode, Name = r.Name }).ToList();
    }

    /// <summary>
    /// Get available shipping options for a warehouse and destination.
    /// Used by order create/edit modals after warehouse selection.
    /// </summary>
    [HttpGet("warehouses/{warehouseId:guid}/shipping-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<WarehouseShippingOptionsResultDto>(StatusCodes.Status200OK)]
    public async Task<WarehouseShippingOptionsResultDto> GetShippingOptionsForWarehouse(
        Guid warehouseId,
        [FromQuery] string destinationCountryCode,
        [FromQuery] string? destinationStateCode = null,
        CancellationToken ct = default)
    {
        return await shippingService.GetShippingOptionsForWarehouseAsync(
            warehouseId,
            destinationCountryCode,
            destinationStateCode,
            ct);
    }

    #endregion

    #region Suppliers

    /// <summary>
    /// Get all suppliers with warehouse count
    /// </summary>
    [HttpGet("suppliers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<SupplierListDto>>(StatusCodes.Status200OK)]
    public async Task<List<SupplierListDto>> GetSuppliers([FromQuery] int maxResults = 1000, CancellationToken ct = default)
    {
        var suppliers = await supplierService.GetSuppliersAsync(ct);
        return suppliers
            .OrderBy(s => s.Name)
            .Take(maxResults)
            .Select(s => new SupplierListDto
            {
                Id = s.Id,
                Name = s.Name,
                Code = s.Code,
                WarehouseCount = s.Warehouses?.Count ?? 0,
                FulfilmentProviderConfigurationId = s.DefaultFulfilmentProviderConfigurationId,
                FulfilmentProviderName = s.DefaultFulfilmentProviderConfiguration?.DisplayName
            })
            .ToList();
    }

    /// <summary>
    /// Get a single supplier by ID with full detail
    /// </summary>
    [HttpGet("suppliers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<SupplierDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSupplier(Guid id, CancellationToken ct)
    {
        var supplier = await supplierService.GetSupplierByIdAsync(id, ct);
        if (supplier == null)
        {
            return NotFound();
        }

        return Ok(MapToSupplierDetailDto(supplier));
    }

    /// <summary>
    /// Create a new supplier
    /// </summary>
    [HttpPost("suppliers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<SupplierDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateSupplier([FromBody] CreateSupplierDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalSuppliersAsync(ct))
        {
            return Forbid();
        }

        if (dto.SupplierDirectProfile != null)
        {
            var profileValidationError = ValidateSupplierDirectProfile(dto.SupplierDirectProfile);
            if (profileValidationError != null)
            {
                return BadRequest(profileValidationError);
            }
        }

        var extendedData = new Dictionary<string, object>();

        // Serialize SupplierDirect profile if provided
        if (dto.SupplierDirectProfile != null)
        {
            var profile = MapFromProfileDto(dto.SupplierDirectProfile);
            extendedData[SupplierDirectExtendedDataKeys.Profile] = profile.ToJson();
        }

        var parameters = new CreateSupplierParameters
        {
            Name = dto.Name,
            Code = dto.Code,
            ContactName = dto.ContactName,
            ContactEmail = dto.ContactEmail,
            ContactPhone = dto.ContactPhone,
            DefaultFulfilmentProviderConfigurationId = dto.FulfilmentProviderConfigurationId,
            ExtendedData = extendedData.Count > 0 ? extendedData : null
        };

        var result = await supplierService.CreateSupplierAsync(parameters, ct);
        if (CrudError(result) is { } error) return error;

        var supplier = result.ResultObject!;
        return Created($"/api/v1/suppliers/{supplier.Id}", MapToSupplierDetailDto(supplier));
    }

    /// <summary>
    /// Update an existing supplier
    /// </summary>
    [HttpPut("suppliers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<SupplierDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSupplier(Guid id, [FromBody] UpdateSupplierDto dto, CancellationToken ct)
    {
        if (!await CanMutateGlobalSuppliersAsync(ct))
        {
            return Forbid();
        }

        // Get existing supplier to merge ExtendedData
        var existingSupplier = await supplierService.GetSupplierByIdAsync(id, ct);
        if (existingSupplier == null)
        {
            return NotFound("Supplier not found");
        }

        // Build ExtendedData with profile changes
        var extendedData = new Dictionary<string, object>(existingSupplier.ExtendedData ?? []);
        SupplierDirectProfile? existingProfile = null;
        if (extendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var existingProfileRaw))
        {
            existingProfile = SupplierDirectProfile.FromJson(existingProfileRaw?.UnwrapJsonElement()?.ToString());
        }

        if (dto.ShouldClearSupplierDirectProfile)
        {
            extendedData.Remove(SupplierDirectExtendedDataKeys.Profile);
        }
        else if (dto.SupplierDirectProfile != null)
        {
            var profileValidationError = ValidateSupplierDirectProfile(dto.SupplierDirectProfile, existingProfile);
            if (profileValidationError != null)
            {
                return BadRequest(profileValidationError);
            }

            var profile = MapFromProfileDto(dto.SupplierDirectProfile, existingProfile);
            extendedData[SupplierDirectExtendedDataKeys.Profile] = profile.ToJson();
        }

        var parameters = new UpdateSupplierParameters
        {
            SupplierId = id,
            Name = dto.Name,
            Code = dto.Code,
            ContactName = dto.ContactName,
            ContactEmail = dto.ContactEmail,
            ContactPhone = dto.ContactPhone,
            DefaultFulfilmentProviderConfigurationId = dto.FulfilmentProviderConfigurationId,
            ShouldClearDefaultFulfilmentProviderId = dto.ShouldClearFulfilmentProviderId,
            ExtendedData = dto.ShouldClearSupplierDirectProfile || dto.SupplierDirectProfile != null ? extendedData : null
        };

        var result = await supplierService.UpdateSupplierAsync(parameters, ct);
        if (CrudError(result) is { } error) return error;

        var supplier = result.ResultObject!;
        return Ok(MapToSupplierDetailDto(supplier));
    }

    /// <summary>
    /// Test FTP/SFTP connection settings for a supplier direct profile.
    /// </summary>
    [HttpPost("suppliers/test-ftp-connection")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<TestSupplierFtpConnectionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestSupplierFtpConnection(
        [FromBody] TestSupplierFtpConnectionDto dto,
        CancellationToken ct = default)
    {
        if (!await CanMutateGlobalSuppliersAsync(ct))
        {
            return Forbid();
        }

        if (!Enum.TryParse<SupplierDirectDeliveryMethod>(dto.DeliveryMethod, true, out var deliveryMethod) ||
            deliveryMethod is not (SupplierDirectDeliveryMethod.Ftp or SupplierDirectDeliveryMethod.Sftp))
        {
            return BadRequest("DeliveryMethod must be either 'Ftp' or 'Sftp'.");
        }

        if (dto.FtpSettings == null)
        {
            return BadRequest("FtpSettings is required.");
        }

        var host = dto.FtpSettings.Host?.Trim();
        var username = dto.FtpSettings.Username?.Trim();
        var password = dto.FtpSettings.Password;

        if (string.IsNullOrWhiteSpace(host))
        {
            return BadRequest("FtpSettings.host is required.");
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return BadRequest("FtpSettings.username is required.");
        }

        if (dto.FtpSettings.Port is { } invalidPort && invalidPort is <= 0 or > 65535)
        {
            return BadRequest("FtpSettings.port must be between 1 and 65535.");
        }

        var useSftp = deliveryMethod == SupplierDirectDeliveryMethod.Sftp;
        var port = dto.FtpSettings.Port ?? (useSftp
            ? SupplierDirectProviderDefaults.DefaultSftpPort
            : SupplierDirectProviderDefaults.DefaultFtpPort);

        if (!Core.Shared.Security.UrlSecurityValidator.TryValidatePublicHost(host, port, out var hostError))
        {
            return BadRequest($"FtpSettings.host is not allowed: {hostError}");
        }

        var isPasswordMissingOrMasked =
            string.IsNullOrWhiteSpace(password) || ProviderSettingsMaskingHelper.IsMaskedValue(password);

        if (isPasswordMissingOrMasked)
        {
            password = null;

            if (dto.SupplierId.HasValue)
            {
                var supplier = await supplierService.GetSupplierByIdAsync(dto.SupplierId.Value, ct);
                if (supplier == null)
                {
                    return NotFound("Supplier not found.");
                }

                if (supplier.ExtendedData?.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var profileObj) == true)
                {
                    var profileJson = profileObj.UnwrapJsonElement()?.ToString();
                    var profile = SupplierDirectProfile.FromJson(profileJson);
                    var storedFtp = profile?.FtpSettings;

                    if (profile != null && storedFtp != null && !string.IsNullOrWhiteSpace(storedFtp.Password))
                    {
                        var storedUseSftp = profile.DeliveryMethod == SupplierDirectDeliveryMethod.Sftp;
                        var storedPort = storedFtp.Port ?? (storedUseSftp
                            ? SupplierDirectProviderDefaults.DefaultSftpPort
                            : SupplierDirectProviderDefaults.DefaultFtpPort);
                        var storedHost = storedFtp.Host?.Trim();
                        var storedUsername = storedFtp.Username?.Trim();

                        var matchesStoredTarget =
                            profile.DeliveryMethod == deliveryMethod &&
                            storedUseSftp == useSftp &&
                            string.Equals(storedHost, host, StringComparison.OrdinalIgnoreCase) &&
                            storedPort == port &&
                            string.Equals(storedUsername, username, StringComparison.Ordinal);

                        if (!matchesStoredTarget)
                        {
                            return BadRequest("FtpSettings.password is required when testing a different host, port, protocol, or username than the saved supplier profile.");
                        }

                        password = _settingsProtector.Unprotect(storedFtp.Password);
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            return BadRequest("FtpSettings.password is required.");
        }

        var remotePath = string.IsNullOrWhiteSpace(dto.FtpSettings.RemotePath)
            ? SupplierDirectProviderDefaults.DefaultRemotePath
            : dto.FtpSettings.RemotePath.Trim();
        var resolvedHost = host!;
        var resolvedUsername = username!;
        var resolvedPassword = password!;

        var connectionSettings = new FtpConnectionSettings
        {
            Host = resolvedHost,
            Port = port,
            Username = resolvedUsername,
            Password = resolvedPassword,
            RemotePath = remotePath,
            UseSftp = useSftp,
            HostFingerprint = useSftp
                ? dto.FtpSettings.HostFingerprint?.Trim()
                : null,
            TimeoutSeconds = SupplierDirectProviderDefaults.DefaultTimeoutSeconds
        };

        try
        {
            await using var client = await ftpClientFactory.CreateClientAsync(connectionSettings, ct);
            var testResult = await client.TestConnectionAsync(ct);

            return Ok(new TestSupplierFtpConnectionResultDto
            {
                Success = testResult.Success,
                ErrorMessage = testResult.ErrorMessage
            });
        }
        catch (Exception ex)
        {
            var safeError = SupplierDirectSecretRedactor.RedactSecrets(ex.Message);
            return Ok(new TestSupplierFtpConnectionResultDto
            {
                Success = false,
                ErrorMessage = safeError
            });
        }
    }

    /// <summary>
    /// Delete a supplier
    /// </summary>
    [HttpDelete("suppliers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSupplier(Guid id, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        if (!await CanMutateGlobalSuppliersAsync(ct))
        {
            return Forbid();
        }

        var result = await supplierService.DeleteSupplierAsync(id, force, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Helpers

    private Address MapAddressFromDto(AddressDto dto)
    {
        var address = addressFactory.CreateAddress(
            dto.Name,
            dto.AddressOne,
            dto.AddressTwo,
            dto.TownCity,
            dto.PostalCode,
            dto.CountryCode,
            dto.CountyState,
            dto.RegionCode,
            dto.Company,
            dto.Phone,
            dto.Email);
        address.Country = dto.Country;
        return address;
    }

    private static string BuildRegionDisplay(string countryCode, string? regionCode)
    {
        // Returns ISO 3166-2 format (e.g., "US-CA", "GB-ENG")
        if (string.IsNullOrWhiteSpace(regionCode))
            return countryCode;
        return $"{countryCode}-{regionCode}";
    }

    private static SupplierDetailDto MapToSupplierDetailDto(Supplier supplier)
    {
        var dto = new SupplierDetailDto
        {
            Id = supplier.Id,
            Name = supplier.Name,
            Code = supplier.Code,
            WarehouseCount = supplier.Warehouses?.Count ?? 0,
            ContactName = supplier.ContactName,
            ContactEmail = supplier.ContactEmail,
            ContactPhone = supplier.ContactPhone,
            FulfilmentProviderConfigurationId = supplier.DefaultFulfilmentProviderConfigurationId,
            FulfilmentProviderName = supplier.DefaultFulfilmentProviderConfiguration?.DisplayName,
            DateCreated = supplier.DateCreated,
            DateUpdated = supplier.DateUpdated
        };

        // Deserialize SupplierDirect profile if present
        if (supplier.ExtendedData?.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var profileObj) == true)
        {
            var profileJson = profileObj.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(profileJson))
            {
                var profile = SupplierDirectProfile.FromJson(profileJson);
                if (profile != null)
                {
                    dto.SupplierDirectProfile = MapToProfileDto(profile);
                }
            }
        }

        return dto;
    }

    private static SupplierDirectProfileDto MapToProfileDto(SupplierDirectProfile profile)
    {
        return new SupplierDirectProfileDto
        {
            SubmissionTrigger = profile.SubmissionTrigger.ToString(),
            DeliveryMethod = profile.DeliveryMethod.ToString(),
            EmailSettings = profile.EmailSettings != null
                ? new EmailDeliverySettingsDto
                {
                    RecipientEmail = profile.EmailSettings.RecipientEmail,
                    CcAddresses = profile.EmailSettings.CcAddresses?.ToList(),
                    SubjectTemplate = profile.EmailSettings.SubjectTemplate,
                    AttachCsv = profile.EmailSettings.AttachCsv,
                    UseEmptyBody = profile.EmailSettings.UseEmptyBody
                }
                : null,
            FtpSettings = profile.FtpSettings != null
                ? new FtpDeliverySettingsDto
                {
                    Host = profile.FtpSettings.Host,
                    Port = profile.FtpSettings.Port,
                    Username = profile.FtpSettings.Username,
                    // Note: Password is intentionally not returned for security
                    RemotePath = profile.FtpSettings.RemotePath,
                    UseSftp = profile.FtpSettings.UseSftp,
                    HostFingerprint = profile.FtpSettings.HostFingerprint
                }
                : null,
            CsvSettings = profile.CsvSettings != null
                ? new CsvDeliverySettingsDto
                {
                    Columns = profile.CsvSettings.Columns.Count > 0
                        ? new Dictionary<string, string>(profile.CsvSettings.Columns)
                        : null,
                    StaticColumns = profile.CsvSettings.StaticColumns.Count > 0
                        ? new Dictionary<string, string>(profile.CsvSettings.StaticColumns)
                        : null,
                    FileNameTemplate = profile.CsvSettings.FileNameTemplate,
                    QuoteAllFields = profile.CsvSettings.QuoteAllFields,
                    IncludeUtf8Bom = profile.CsvSettings.IncludeUtf8Bom,
                    SanitizeFormulas = profile.CsvSettings.SanitizeFormulas
                }
                : null
        };
    }

    private SupplierDirectProfile MapFromProfileDto(
        SupplierDirectProfileDto dto,
        SupplierDirectProfile? existingProfile = null)
    {
        var submissionTrigger = existingProfile?.SubmissionTrigger ?? SupplierDirectSubmissionTrigger.OnPaid;
        if (!string.IsNullOrWhiteSpace(dto.SubmissionTrigger) &&
            Enum.TryParse<SupplierDirectSubmissionTrigger>(dto.SubmissionTrigger, true, out var parsedTrigger))
        {
            submissionTrigger = parsedTrigger;
        }

        // Parse delivery method
        var deliveryMethod = Enum.TryParse<SupplierDirectDeliveryMethod>(dto.DeliveryMethod, true, out var method)
            ? method
            : SupplierDirectDeliveryMethod.Email;

        FtpDeliverySettings? ftpSettings = existingProfile?.FtpSettings;
        if (dto.FtpSettings != null)
        {
            var submittedPassword = dto.FtpSettings.Password;
            var hasNewPassword = !string.IsNullOrWhiteSpace(submittedPassword) &&
                                 !ProviderSettingsMaskingHelper.IsMaskedValue(submittedPassword);
            var canCarryOverPassword = existingProfile?.FtpSettings?.Password is { Length: > 0 } &&
                                       MatchesStoredFtpTarget(deliveryMethod, dto.FtpSettings, existingProfile);
            var resolvedPassword = hasNewPassword
                ? _settingsProtector.Protect(submittedPassword!)
                : canCarryOverPassword
                    ? _settingsProtector.Protect(existingProfile!.FtpSettings!.Password!)
                    : null;

            ftpSettings = new FtpDeliverySettings
            {
                Host = dto.FtpSettings.Host,
                Port = dto.FtpSettings.Port,
                Username = dto.FtpSettings.Username,
                Password = resolvedPassword,
                RemotePath = dto.FtpSettings.RemotePath,
                UseSftp = dto.FtpSettings.UseSftp,
                HostFingerprint = dto.FtpSettings.HostFingerprint
            };
        }
        else if (ftpSettings?.Password is { Length: > 0 } existingStoredPassword)
        {
            // Never carry over a stored FTP/SFTP password when the delivery method/protocol changed (e.g. SFTP -> FTP).
            var canCarryOverWithoutFtpDto = existingProfile != null && existingProfile.DeliveryMethod == deliveryMethod;
            ftpSettings = ftpSettings with
            {
                Password = canCarryOverWithoutFtpDto
                    ? _settingsProtector.Protect(existingStoredPassword)
                    : null
            };
        }

        return new SupplierDirectProfile
        {
            SubmissionTrigger = submissionTrigger,
            DeliveryMethod = deliveryMethod,
            EmailSettings = dto.EmailSettings != null
                ? new EmailDeliverySettings
                {
                    RecipientEmail = string.IsNullOrWhiteSpace(dto.EmailSettings.RecipientEmail)
                        ? null
                        : dto.EmailSettings.RecipientEmail.Trim(),
                    CcAddresses = dto.EmailSettings.CcAddresses?.ToList(),
                    SubjectTemplate = string.IsNullOrWhiteSpace(dto.EmailSettings.SubjectTemplate)
                        ? null
                        : dto.EmailSettings.SubjectTemplate.Trim(),
                    AttachCsv = dto.EmailSettings.AttachCsv,
                    UseEmptyBody = dto.EmailSettings.AttachCsv && dto.EmailSettings.UseEmptyBody
                }
                : existingProfile?.EmailSettings,
            FtpSettings = ftpSettings,
            CsvSettings = dto.CsvSettings != null
                ? BuildCsvSettings(dto.CsvSettings)
                : existingProfile?.CsvSettings
        };
    }

    private static string? ValidateSupplierDirectProfile(
        SupplierDirectProfileDto dto,
        SupplierDirectProfile? existingProfile = null)
    {
        if (!string.IsNullOrWhiteSpace(dto.SubmissionTrigger) &&
            !Enum.TryParse<SupplierDirectSubmissionTrigger>(dto.SubmissionTrigger, true, out _))
        {
            return "SupplierDirectProfile.submissionTrigger must be one of: OnPaid, ExplicitRelease.";
        }

        if (!Enum.TryParse<SupplierDirectDeliveryMethod>(dto.DeliveryMethod, true, out var deliveryMethod))
        {
            return "SupplierDirectProfile.deliveryMethod must be one of: Email, Ftp, Sftp.";
        }

        if (dto.EmailSettings?.RecipientEmail is { } recipientEmail &&
            !string.IsNullOrWhiteSpace(recipientEmail) &&
            !IsValidEmailAddress(recipientEmail))
        {
            return "SupplierDirectProfile.emailSettings.recipientEmail is invalid.";
        }

        var ccAddresses = dto.EmailSettings?.CcAddresses?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToList() ?? [];
        if (ccAddresses.Any(cc => !IsValidEmailAddress(cc)))
        {
            return "SupplierDirectProfile.emailSettings.ccAddresses contains an invalid email address.";
        }

        if (dto.EmailSettings?.SubjectTemplate != null &&
            !SupplierDirectTemplateResolver.TryValidateTemplate(dto.EmailSettings.SubjectTemplate, out var subjectError))
        {
            return $"SupplierDirectProfile.emailSettings.subjectTemplate is invalid: {subjectError}";
        }

        if (dto.EmailSettings is { UseEmptyBody: true, AttachCsv: false })
        {
            return "SupplierDirectProfile.emailSettings.useEmptyBody requires attachCsv to be enabled.";
        }

        if (dto.FtpSettings?.Port is { } port && port is <= 0 or > 65535)
        {
            return "SupplierDirectProfile.ftpSettings.port must be between 1 and 65535.";
        }

        if (dto.CsvSettings != null)
        {
            var csvValidationError = ValidateCsvSettings(dto.CsvSettings);
            if (csvValidationError != null)
            {
                return csvValidationError;
            }
        }

        if (deliveryMethod is SupplierDirectDeliveryMethod.Ftp or SupplierDirectDeliveryMethod.Sftp)
        {
            var useSftp = deliveryMethod == SupplierDirectDeliveryMethod.Sftp;
            var effectivePort = dto.FtpSettings?.Port ?? (useSftp
                ? SupplierDirectProviderDefaults.DefaultSftpPort
                : SupplierDirectProviderDefaults.DefaultFtpPort);
            var submittedHost = dto.FtpSettings?.Host?.Trim();
            if (!string.IsNullOrWhiteSpace(submittedHost) &&
                !Core.Shared.Security.UrlSecurityValidator.TryValidatePublicHost(submittedHost, effectivePort, out var hostError))
            {
                return $"SupplierDirectProfile.ftpSettings.host is not allowed: {hostError}";
            }

            var submittedPassword = dto.FtpSettings?.Password;
            var isPasswordMissingOrMasked =
                string.IsNullOrWhiteSpace(submittedPassword) ||
                ProviderSettingsMaskingHelper.IsMaskedValue(submittedPassword);

            if (dto.FtpSettings == null &&
                existingProfile?.FtpSettings?.Password is { Length: > 0 } &&
                existingProfile.DeliveryMethod != deliveryMethod)
            {
                return "SupplierDirectProfile.ftpSettings.password must be re-entered when changing the FTP/SFTP host, port, protocol, or username.";
            }

            if (dto.FtpSettings != null &&
                isPasswordMissingOrMasked &&
                existingProfile?.FtpSettings?.Password is { Length: > 0 } &&
                !MatchesStoredFtpTarget(deliveryMethod, dto.FtpSettings, existingProfile))
            {
                return "SupplierDirectProfile.ftpSettings.password must be re-entered when changing the FTP/SFTP host, port, protocol, or username.";
            }

            if (dto.FtpSettings?.Password != null &&
                string.IsNullOrWhiteSpace(dto.FtpSettings.Password) &&
                string.IsNullOrWhiteSpace(existingProfile?.FtpSettings?.Password))
            {
                return "SupplierDirectProfile.ftpSettings.password cannot be empty when no existing password is stored.";
            }
        }

        return null;
    }

    private static bool MatchesStoredFtpTarget(
        SupplierDirectDeliveryMethod newDeliveryMethod,
        FtpDeliverySettingsDto newFtpSettings,
        SupplierDirectProfile existingProfile)
    {
        var storedFtp = existingProfile.FtpSettings;
        if (storedFtp == null)
        {
            return false;
        }

        var newUseSftp = newDeliveryMethod == SupplierDirectDeliveryMethod.Sftp;
        var storedUseSftp = existingProfile.DeliveryMethod == SupplierDirectDeliveryMethod.Sftp;
        var newPort = newFtpSettings.Port ?? (newUseSftp
            ? SupplierDirectProviderDefaults.DefaultSftpPort
            : SupplierDirectProviderDefaults.DefaultFtpPort);
        var storedPort = storedFtp.Port ?? (storedUseSftp
            ? SupplierDirectProviderDefaults.DefaultSftpPort
            : SupplierDirectProviderDefaults.DefaultFtpPort);

        return existingProfile.DeliveryMethod == newDeliveryMethod &&
               storedUseSftp == newUseSftp &&
               storedFtp.UseSftp == newFtpSettings.UseSftp &&
               string.Equals(storedFtp.Host?.Trim(), newFtpSettings.Host?.Trim(), StringComparison.OrdinalIgnoreCase) &&
               storedPort == newPort &&
               string.Equals(storedFtp.Username?.Trim(), newFtpSettings.Username?.Trim(), StringComparison.Ordinal);
    }

    private static CsvColumnMapping? BuildCsvSettings(CsvDeliverySettingsDto dto)
    {
        var columns = NormalizeDictionary(dto.Columns, allowEmptyValue: false);
        var staticColumns = NormalizeDictionary(dto.StaticColumns, allowEmptyValue: true);
        var fileNameTemplate = string.IsNullOrWhiteSpace(dto.FileNameTemplate)
            ? null
            : dto.FileNameTemplate.Trim();

        var hasFormattingOverrides =
            fileNameTemplate != null ||
            dto.QuoteAllFields ||
            !dto.IncludeUtf8Bom ||
            !dto.SanitizeFormulas;

        if (columns.Count == 0 && staticColumns.Count == 0 && !hasFormattingOverrides)
        {
            return null;
        }

        return new CsvColumnMapping
        {
            Columns = columns,
            StaticColumns = staticColumns,
            FileNameTemplate = fileNameTemplate,
            QuoteAllFields = dto.QuoteAllFields,
            IncludeUtf8Bom = dto.IncludeUtf8Bom,
            SanitizeFormulas = dto.SanitizeFormulas
        };
    }

    private static Dictionary<string, string> NormalizeDictionary(
        Dictionary<string, string>? source,
        bool allowEmptyValue)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (source == null)
        {
            return normalized;
        }

        foreach (var entry in source)
        {
            var key = entry.Key?.Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var value = entry.Value?.Trim() ?? string.Empty;
            if (!allowEmptyValue && string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            normalized[key] = value;
        }

        return normalized;
    }

    private static string? ValidateCsvSettings(CsvDeliverySettingsDto dto)
    {
        if (dto.FileNameTemplate != null &&
            !SupplierDirectTemplateResolver.TryValidateTemplate(dto.FileNameTemplate, out var fileNameError))
        {
            return $"SupplierDirectProfile.csvSettings.fileNameTemplate is invalid: {fileNameError}";
        }

        if (dto.Columns != null)
        {
            var seenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in dto.Columns)
            {
                if (string.IsNullOrWhiteSpace(column.Key))
                {
                    return "SupplierDirectProfile.csvSettings.columns has an empty field key.";
                }

                var trimmedKey = column.Key.Trim();
                if (trimmedKey.StartsWith("SupplierDirect:", StringComparison.OrdinalIgnoreCase) ||
                    trimmedKey.StartsWith("Fulfilment:SupplierDirect:", StringComparison.OrdinalIgnoreCase))
                {
                    return $"SupplierDirectProfile.csvSettings.columns cannot reference internal transport key '{column.Key}'.";
                }

                if (!seenFields.Add(trimmedKey))
                {
                    return $"SupplierDirectProfile.csvSettings.columns contains a duplicate field key '{column.Key}'.";
                }

                if (string.IsNullOrWhiteSpace(column.Value))
                {
                    return $"SupplierDirectProfile.csvSettings.columns field '{column.Key}' requires a header value.";
                }
            }
        }

        if (dto.StaticColumns != null)
        {
            var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var staticColumn in dto.StaticColumns)
            {
                if (string.IsNullOrWhiteSpace(staticColumn.Key))
                {
                    return "SupplierDirectProfile.csvSettings.staticColumns has an empty header key.";
                }

                if (!seenHeaders.Add(staticColumn.Key.Trim()))
                {
                    return $"SupplierDirectProfile.csvSettings.staticColumns contains a duplicate header '{staticColumn.Key}'.";
                }
            }
        }

        return null;
    }

    private static bool IsValidEmailAddress(string email)
    {
        try
        {
            _ = new System.Net.Mail.MailAddress(email);
            return true;
        }
        catch
        {
            return false;
        }
    }

    #endregion
}
