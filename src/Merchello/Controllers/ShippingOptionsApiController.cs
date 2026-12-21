using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ShippingOptionsApiController(
    IShippingOptionService service) : MerchelloApiControllerBase
{
    #region Shipping Options

    /// <summary>
    /// Get all shipping options
    /// </summary>
    [HttpGet("shipping-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<ShippingOptionListItemDto>>(StatusCodes.Status200OK)]
    public async Task<List<ShippingOptionListItemDto>> GetAll(CancellationToken ct)
    {
        return await service.GetAllAsync(ct);
    }

    /// <summary>
    /// Get shipping option by ID with costs and weight tiers
    /// </summary>
    [HttpGet("shipping-options/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<ShippingOptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        var option = await service.GetByIdAsync(id, ct);
        return option == null ? NotFound() : Ok(option);
    }

    /// <summary>
    /// Create a new shipping option
    /// </summary>
    [HttpPost("shipping-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingOptionDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create([FromBody] CreateShippingOptionDto dto, CancellationToken ct)
    {
        var result = await service.CreateAsync(dto, ct);
        if (CrudError(result) is { } error) return error;

        var detail = await service.GetByIdAsync(result.ResultObject!.Id, ct);
        return CreatedAtAction(nameof(GetById), new { id = result.ResultObject.Id }, detail);
    }

    /// <summary>
    /// Update a shipping option
    /// </summary>
    [HttpPut("shipping-options/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingOptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid id, [FromBody] CreateShippingOptionDto dto, CancellationToken ct)
    {
        var result = await service.UpdateAsync(id, dto, ct);
        if (CrudError(result) is { } error) return error;

        var detail = await service.GetByIdAsync(id, ct);
        return Ok(detail);
    }

    /// <summary>
    /// Delete a shipping option
    /// </summary>
    [HttpDelete("shipping-options/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var result = await service.DeleteAsync(id, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Shipping Costs

    /// <summary>
    /// Add a cost to a shipping option
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/costs")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingCostDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddCost(Guid optionId, [FromBody] CreateShippingCostDto dto, CancellationToken ct)
    {
        var result = await service.AddCostAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var cost = result.ResultObject!;
        return Created($"/api/v1/shipping-costs/{cost.Id}", new ShippingCostDto
        {
            Id = cost.Id,
            CountryCode = cost.CountryCode,
            RegionCode = cost.RegionCode,
            Cost = cost.Cost,
            RegionDisplay = Core.Shipping.Services.ShippingOptionService.FormatRegion(cost.CountryCode, cost.RegionCode)
        });
    }

    /// <summary>
    /// Add or bulk-update shipping costs for multiple destinations in a single atomic operation
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/costs/batch")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<BatchShippingCostsResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BatchUpsertCosts(Guid optionId, [FromBody] BatchShippingCostsDto dto, CancellationToken ct)
    {
        var result = await service.BatchUpsertCostsAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Update a shipping cost
    /// </summary>
    [HttpPut("shipping-costs/{costId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingCostDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateCost(Guid costId, [FromBody] CreateShippingCostDto dto, CancellationToken ct)
    {
        var result = await service.UpdateCostAsync(costId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var cost = result.ResultObject!;
        return Ok(new ShippingCostDto
        {
            Id = cost.Id,
            CountryCode = cost.CountryCode,
            RegionCode = cost.RegionCode,
            Cost = cost.Cost,
            RegionDisplay = Core.Shipping.Services.ShippingOptionService.FormatRegion(cost.CountryCode, cost.RegionCode)
        });
    }

    /// <summary>
    /// Delete a shipping cost
    /// </summary>
    [HttpDelete("shipping-costs/{costId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteCost(Guid costId, CancellationToken ct)
    {
        var result = await service.DeleteCostAsync(costId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Weight Tiers

    /// <summary>
    /// Add a weight tier to a shipping option
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/weight-tiers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingWeightTierDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddWeightTier(Guid optionId, [FromBody] CreateShippingWeightTierDto dto, CancellationToken ct)
    {
        var result = await service.AddWeightTierAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var tier = result.ResultObject!;
        return Created($"/api/v1/shipping-weight-tiers/{tier.Id}", new ShippingWeightTierDto
        {
            Id = tier.Id,
            CountryCode = tier.CountryCode,
            RegionCode = tier.RegionCode,
            MinWeightKg = tier.MinWeightKg,
            MaxWeightKg = tier.MaxWeightKg,
            Surcharge = tier.Surcharge,
            WeightRangeDisplay = Core.Shipping.Services.ShippingOptionService.FormatWeightRange(tier.MinWeightKg, tier.MaxWeightKg),
            RegionDisplay = Core.Shipping.Services.ShippingOptionService.FormatRegion(tier.CountryCode, tier.RegionCode)
        });
    }

    /// <summary>
    /// Update a weight tier
    /// </summary>
    [HttpPut("shipping-weight-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingWeightTierDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateWeightTier(Guid tierId, [FromBody] CreateShippingWeightTierDto dto, CancellationToken ct)
    {
        var result = await service.UpdateWeightTierAsync(tierId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var tier = result.ResultObject!;
        return Ok(new ShippingWeightTierDto
        {
            Id = tier.Id,
            CountryCode = tier.CountryCode,
            RegionCode = tier.RegionCode,
            MinWeightKg = tier.MinWeightKg,
            MaxWeightKg = tier.MaxWeightKg,
            Surcharge = tier.Surcharge,
            WeightRangeDisplay = Core.Shipping.Services.ShippingOptionService.FormatWeightRange(tier.MinWeightKg, tier.MaxWeightKg),
            RegionDisplay = Core.Shipping.Services.ShippingOptionService.FormatRegion(tier.CountryCode, tier.RegionCode)
        });
    }

    /// <summary>
    /// Delete a weight tier
    /// </summary>
    [HttpDelete("shipping-weight-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteWeightTier(Guid tierId, CancellationToken ct)
    {
        var result = await service.DeleteWeightTierAsync(tierId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Postcode Rules

    /// <summary>
    /// Add a postcode rule to a shipping option
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/postcode-rules")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingPostcodeRuleDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddPostcodeRule(Guid optionId, [FromBody] CreateShippingPostcodeRuleDto dto, CancellationToken ct)
    {
        var result = await service.AddPostcodeRuleAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var rule = result.ResultObject!;
        return Created($"/api/v1/shipping-postcode-rules/{rule.Id}", rule);
    }

    /// <summary>
    /// Update a postcode rule
    /// </summary>
    [HttpPut("shipping-postcode-rules/{ruleId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingPostcodeRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdatePostcodeRule(Guid ruleId, [FromBody] CreateShippingPostcodeRuleDto dto, CancellationToken ct)
    {
        var result = await service.UpdatePostcodeRuleAsync(ruleId, dto, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject!);
    }

    /// <summary>
    /// Delete a postcode rule
    /// </summary>
    [HttpDelete("shipping-postcode-rules/{ruleId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePostcodeRule(Guid ruleId, CancellationToken ct)
    {
        var result = await service.DeletePostcodeRuleAsync(ruleId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Price Tiers

    /// <summary>
    /// Add an order-value price tier to a shipping option
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/price-tiers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingPriceTierDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddPriceTier(Guid optionId, [FromBody] CreateShippingPriceTierDto dto, CancellationToken ct)
    {
        var result = await service.AddPriceTierAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var tier = result.ResultObject!;
        return Created($"/api/v1/shipping-price-tiers/{tier.Id}", tier);
    }

    /// <summary>
    /// Update an order-value price tier
    /// </summary>
    [HttpPut("shipping-price-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingPriceTierDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdatePriceTier(Guid tierId, [FromBody] CreateShippingPriceTierDto dto, CancellationToken ct)
    {
        var result = await service.UpdatePriceTierAsync(tierId, dto, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject!);
    }

    /// <summary>
    /// Delete an order-value price tier
    /// </summary>
    [HttpDelete("shipping-price-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePriceTier(Guid tierId, CancellationToken ct)
    {
        var result = await service.DeletePriceTierAsync(tierId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Quantity Tiers

    /// <summary>
    /// Add an item-quantity tier to a shipping option
    /// </summary>
    [HttpPost("shipping-options/{optionId:guid}/quantity-tiers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingQuantityTierDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AddQuantityTier(Guid optionId, [FromBody] CreateShippingQuantityTierDto dto, CancellationToken ct)
    {
        var result = await service.AddQuantityTierAsync(optionId, dto, ct);
        if (CrudError(result) is { } error) return error;

        var tier = result.ResultObject!;
        return Created($"/api/v1/shipping-quantity-tiers/{tier.Id}", tier);
    }

    /// <summary>
    /// Update an item-quantity tier
    /// </summary>
    [HttpPut("shipping-quantity-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ShippingQuantityTierDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateQuantityTier(Guid tierId, [FromBody] CreateShippingQuantityTierDto dto, CancellationToken ct)
    {
        var result = await service.UpdateQuantityTierAsync(tierId, dto, ct);
        if (CrudError(result) is { } error) return error;

        return Ok(result.ResultObject!);
    }

    /// <summary>
    /// Delete an item-quantity tier
    /// </summary>
    [HttpDelete("shipping-quantity-tiers/{tierId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteQuantityTier(Guid tierId, CancellationToken ct)
    {
        var result = await service.DeleteQuantityTierAsync(tierId, ct);
        if (CrudError(result) is { } error) return error;

        return NoContent();
    }

    #endregion
}
