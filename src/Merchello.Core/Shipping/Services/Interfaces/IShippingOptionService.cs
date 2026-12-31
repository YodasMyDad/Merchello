using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Shipping.Services.Interfaces;

public interface IShippingOptionService
{
    // Shipping Options
    Task<List<ShippingOptionListItemDto>> GetAllAsync(CancellationToken ct = default);
    Task<ShippingOptionDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Get distinct service types configured for a provider.
    /// Used by the test functionality to validate configured shipping methods.
    /// </summary>
    Task<List<string>> GetConfiguredServiceTypesAsync(string providerKey, CancellationToken ct = default);
    Task<CrudResult<ShippingOption>> CreateAsync(CreateShippingOptionDto dto, CancellationToken ct = default);
    Task<CrudResult<ShippingOption>> UpdateAsync(Guid id, CreateShippingOptionDto dto, CancellationToken ct = default);
    Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default);

    // Shipping Costs
    Task<CrudResult<ShippingCost>> AddCostAsync(Guid optionId, CreateShippingCostDto dto, CancellationToken ct = default);
    Task<CrudResult<ShippingCost>> UpdateCostAsync(Guid costId, CreateShippingCostDto dto, CancellationToken ct = default);
    Task<CrudResult<bool>> DeleteCostAsync(Guid costId, CancellationToken ct = default);

    Task<CrudResult<BatchShippingCostsResultDto>> BatchUpsertCostsAsync(
        Guid optionId,
        BatchShippingCostsDto dto,
        CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<BatchShippingCostsResultDto>());

    // Weight Tiers
    Task<CrudResult<ShippingWeightTier>> AddWeightTierAsync(Guid optionId, CreateShippingWeightTierDto dto, CancellationToken ct = default);
    Task<CrudResult<ShippingWeightTier>> UpdateWeightTierAsync(Guid tierId, CreateShippingWeightTierDto dto, CancellationToken ct = default);
    Task<CrudResult<bool>> DeleteWeightTierAsync(Guid tierId, CancellationToken ct = default);

    // Postcode Rules
    Task<CrudResult<ShippingPostcodeRuleDto>> AddPostcodeRuleAsync(Guid optionId, CreateShippingPostcodeRuleDto dto, CancellationToken ct = default);
    Task<CrudResult<ShippingPostcodeRuleDto>> UpdatePostcodeRuleAsync(Guid ruleId, CreateShippingPostcodeRuleDto dto, CancellationToken ct = default);
    Task<CrudResult<bool>> DeletePostcodeRuleAsync(Guid ruleId, CancellationToken ct = default);

    // Price Tiers (Order-Value Tiers) — DIMs preserve backward compatibility for existing mocks
    Task<CrudResult<ShippingPriceTierDto>> AddPriceTierAsync(Guid optionId, CreateShippingPriceTierDto dto, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<ShippingPriceTierDto>());

    Task<CrudResult<ShippingPriceTierDto>> UpdatePriceTierAsync(Guid tierId, CreateShippingPriceTierDto dto, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<ShippingPriceTierDto>());

    Task<CrudResult<bool>> DeletePriceTierAsync(Guid tierId, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<bool>());

    // Quantity Tiers (Item-Quantity Tiers) — DIMs preserve backward compatibility for existing mocks
    Task<CrudResult<ShippingQuantityTierDto>> AddQuantityTierAsync(Guid optionId, CreateShippingQuantityTierDto dto, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<ShippingQuantityTierDto>());

    Task<CrudResult<ShippingQuantityTierDto>> UpdateQuantityTierAsync(Guid tierId, CreateShippingQuantityTierDto dto, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<ShippingQuantityTierDto>());

    Task<CrudResult<bool>> DeleteQuantityTierAsync(Guid tierId, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<bool>());
}
