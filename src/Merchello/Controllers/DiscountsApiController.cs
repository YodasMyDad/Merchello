using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Discounts.Dtos;
using Merchello.Core.Discounts.Extensions;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class DiscountsApiController(
    IDiscountService discountService,
    IDiscountRuleNameResolver ruleNameResolver,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> merchelloSettings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IDiscountRuleProviderRegistry? ruleProviderRegistry = null) : MerchelloApiControllerBase
{
    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct) =>
        storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode
            : merchelloSettings.Value.StoreCurrencyCode;
    #region Discount CRUD

    /// <summary>
    /// Get discounts with filtering and pagination
    /// </summary>
    [HttpGet("discounts")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<DiscountPageDto>(StatusCodes.Status200OK)]
    public async Task<DiscountPageDto> GetDiscounts(
        [FromQuery] DiscountStatus? status,
        [FromQuery] DiscountCategory? category,
        [FromQuery] DiscountMethod? method,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] DiscountOrderBy orderBy = DiscountOrderBy.DateCreated,
        [FromQuery] bool descending = true,
        CancellationToken ct = default)
    {
        var parameters = new DiscountQueryParameters
        {
            Status = status,
            Category = category,
            Method = method,
            SearchTerm = search,
            Page = page,
            PageSize = pageSize,
            OrderBy = orderBy,
            Descending = descending
        };

        var result = await discountService.QueryAsync(parameters, ct);

        // Get usage counts for all discounts on this page in a single query
        var discountIds = result.Items.Select(d => d.Id).ToList();
        var usageCounts = await discountService.GetUsageCountsAsync(discountIds, ct);
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(ct);

        return new DiscountPageDto
        {
            Items = result.Items.Select(d => MapToListItemDto(d, usageCounts.GetValueOrDefault(d.Id, 0), storeCurrencyCode)).ToList(),
            Page = result.PageIndex,
            PageSize = pageSize,
            TotalItems = result.TotalItems,
            TotalPages = result.TotalPages,
            HasPreviousPage = result.HasPreviousPage,
            HasNextPage = result.HasNextPage
        };
    }

    /// <summary>
    /// Get a discount by ID
    /// </summary>
    [HttpGet("discounts/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<DiscountDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDiscount(Guid id, CancellationToken ct)
    {
        var discount = await discountService.GetByIdAsync(id, ct);
        if (discount == null) return NotFound();

        return Ok(await BuildDiscountDetailAsync(discount, ct));
    }

    /// <summary>
    /// Create a new discount
    /// </summary>
    [HttpPost("discounts")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<DiscountDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateDiscount([FromBody] CreateDiscountDto dto, CancellationToken ct)
    {
        var parameters = MapToCreateParameters(dto);

        var result = await discountService.CreateAsync(parameters, ct);
        var errors = result.Messages
            .Where(m => m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Error)
            .Select(m => m.Message)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToList();
        if (errors.Count > 0 || result.ResultObject == null)
        {
            return BadRequest(new { errors });
        }

        var detailDto = await BuildDiscountDetailAsync(result.ResultObject, ct);
        return CreatedAtAction(nameof(GetDiscount), new { id = result.ResultObject.Id }, detailDto);
    }

    /// <summary>
    /// Update a discount
    /// </summary>
    [HttpPut("discounts/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<DiscountDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateDiscount(Guid id, [FromBody] UpdateDiscountDto dto, CancellationToken ct)
    {
        var parameters = MapToUpdateParameters(dto);

        var result = await discountService.UpdateAsync(id, parameters, ct);
        var errors = result.Messages
            .Where(m => m.ResultMessageType == Core.Shared.Models.Enums.ResultMessageType.Error)
            .Select(m => m.Message)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToList();
        if (errors.Count > 0 || result.ResultObject == null)
        {
            if (errors.Contains(DiscountService.ChangedSinceLoadedMessage))
            {
                return Conflict(new { errors, isChangedSinceLoaded = true });
            }

            if (errors.Any(e => e?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true))
            {
                return NotFound();
            }

            return BadRequest(new { errors });
        }

        return Ok(await BuildDiscountDetailAsync(result.ResultObject, ct));
    }

    /// <summary>
    /// Delete a discount
    /// </summary>
    [HttpDelete("discounts/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteDiscount(Guid id, CancellationToken ct)
    {
        var result = await discountService.DeleteAsync(id, ct);
        if (CrudErrors(result) is { } error) return error;

        return NoContent();
    }

    #endregion

    #region Status Management

    /// <summary>
    /// Activate a discount
    /// </summary>
    [HttpPost("discounts/{id:guid}/activate")]
    [HttpPut("discounts/{id:guid}/activate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<DiscountDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ActivateDiscount(Guid id, CancellationToken ct)
    {
        var result = await discountService.ActivateAsync(id, ct);
        if (CrudErrors(result) is { } error) return error;

        return Ok(await GetDiscountDetailAsync(id, ct));
    }

    /// <summary>
    /// Deactivate a discount
    /// </summary>
    [HttpPost("discounts/{id:guid}/deactivate")]
    [HttpPut("discounts/{id:guid}/deactivate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<DiscountDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeactivateDiscount(Guid id, CancellationToken ct)
    {
        var result = await discountService.DeactivateAsync(id, ct);
        if (CrudErrors(result) is { } error) return error;

        return Ok(await GetDiscountDetailAsync(id, ct));
    }

    #endregion

    #region Code Management

    /// <summary>
    /// Generate a unique discount code
    /// </summary>
    [HttpGet("discounts/generate-code")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<object>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GenerateCode([FromQuery] int length = 8, CancellationToken ct = default)
    {
        var clampedLength = Math.Clamp(length, 4, 32);
        var code = await discountService.GenerateUniqueCodeAsync(clampedLength, ct);
        return Ok(new { code });
    }

    /// <summary>
    /// Validate a discount code is available
    /// </summary>
    [HttpGet("discounts/validate-code")]
    [HttpGet("discounts/check-code")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<object>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ValidateCode(
        [FromQuery] string? code,
        [FromQuery] Guid? excludeId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Ok(new { isAvailable = false, available = false });
        }

        var isAvailable = await discountService.IsCodeAvailableAsync(code, excludeId, ct);
        return Ok(new { isAvailable, available = isAvailable });
    }

    /// <summary>
    /// Lists all discovered composable discount rule providers (built-in and developer plugins).
    /// </summary>
    [HttpGet("discounts/rule-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<List<DiscountRuleProviderDto>>(StatusCodes.Status200OK)]
    public IActionResult GetRuleProviders()
    {
        if (ruleProviderRegistry == null)
        {
            return Ok(new List<DiscountRuleProviderDto>());
        }

        var providers = ruleProviderRegistry.GetAllProviders()
            .Select(p => new DiscountRuleProviderDto
            {
                Alias = p.Alias,
                DisplayName = p.DisplayName,
                Description = p.Description,
                IsLineItemRule = p.IsLineItemRule,
                SettingKeys = p.SettingKeys.ToList()
            })
            .ToList();

        return Ok(providers);
    }

    /// <summary>
    /// Generates a batch of unique bulk coupon codes for a code-based discount.
    /// </summary>
    [HttpPost("discounts/{id:guid}/bulk-codes")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType<List<DiscountCouponCodeDto>>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GenerateBulkCodes(Guid id, [FromBody] GenerateBulkCouponCodesDto dto, CancellationToken ct)
    {
        var result = await discountService.GenerateBulkCouponCodesAsync(new GenerateBulkCouponCodesParameters
        {
            DiscountId = id,
            Count = dto.Count,
            Prefix = dto.Prefix,
            CodeLength = dto.CodeLength,
            BatchName = dto.BatchName,
            MaxRedemptions = dto.MaxRedemptions,
            ExpiresAtUtc = dto.ExpiresAtUtc
        }, ct);

        if (CrudErrors(result) is { } error) return error;

        var dtos = (result.ResultObject ?? []).Select(MapBulkCodeToDto).ToList();
        return StatusCode(StatusCodes.Status201Created, dtos);
    }

    /// <summary>
    /// Lists bulk coupon codes generated for a discount.
    /// </summary>
    [HttpGet("discounts/{id:guid}/bulk-codes")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<DiscountCouponCodePageDto>(StatusCodes.Status200OK)]
    public async Task<DiscountCouponCodePageDto> GetBulkCodes(
        Guid id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? batchName = null,
        [FromQuery] bool? redeemedOnly = null,
        CancellationToken ct = default)
    {
        var codes = await discountService.GetBulkCouponCodesAsync(id, page, pageSize, batchName, redeemedOnly, ct);
        return new DiscountCouponCodePageDto(
            codes.Items.Select(MapBulkCodeToDto).ToList(),
            codes.TotalItems,
            codes.PageIndex,
            pageSize);
    }

    /// <summary>
    /// Streams bulk coupon codes for a discount as a UTF-8 BOM CSV file without loading all codes into memory.
    /// </summary>
    [HttpGet("discounts/{id:guid}/bulk-codes/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExportBulkCodes(
        Guid id,
        [FromQuery] string? batchName = null,
        [FromQuery] bool? redeemedOnly = null,
        CancellationToken ct = default)
    {
        var discount = await discountService.GetByIdAsync(id, ct);
        if (discount == null)
        {
            return NotFound();
        }

        var rawSlug = new string(
            (discount.Name ?? "discount")
                .ToLowerInvariant()
                .Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-')
                .ToArray());
        var safeName = System.Text.RegularExpressions.Regex.Replace(rawSlug, "-{2,}", "-").Trim('-');
        if (safeName.Length > 60)
        {
            safeName = safeName[..60].TrimEnd('-');
        }
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "discount";
        }

        var fileName = $"coupon-codes-{safeName}-{DateTime.UtcNow:yyyyMMdd}.csv";
        return new BulkCouponCsvExportActionResult(discountService, id, batchName, redeemedOnly, fileName);
    }

    /// <summary>
    /// Revokes an individual bulk coupon code.
    /// </summary>
    [HttpDelete("discounts/{id:guid}/bulk-codes/{codeId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeBulkCode(Guid id, Guid codeId, CancellationToken ct)
    {
        var result = await discountService.RevokeBulkCouponCodeAsync(id, codeId, ct);
        if (CrudErrors(result) is { } error) return error;
        return NoContent();
    }

    private static DiscountCouponCodeDto MapBulkCodeToDto(DiscountCouponCode code) => new()
    {
        Id = code.Id,
        DiscountId = code.DiscountId,
        Code = code.Code,
        BatchName = code.BatchName,
        MaxRedemptions = code.MaxRedemptions,
        RedemptionCount = code.RedemptionCount,
        RedeemedByCustomerId = code.RedeemedByCustomerId,
        RedeemedInvoiceId = code.RedeemedInvoiceId,
        RedeemedAtUtc = code.RedeemedAtUtc,
        ExpiresAtUtc = code.ExpiresAtUtc,
        IsRevoked = code.IsRevoked,
        DateCreated = code.DateCreated
    };

    #endregion

    #region Reporting

    /// <summary>
    /// Get performance metrics for a discount
    /// </summary>
    [HttpGet("discounts/{id:guid}/performance")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsRead)]
    [ProducesResponseType<DiscountPerformanceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPerformance(
        Guid id,
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        CancellationToken ct)
    {
        var result = await discountService.GetPerformanceAsync(new GetDiscountPerformanceParameters
        {
            DiscountId = id,
            StartDate = startDate,
            EndDate = endDate
        }, ct);
        if (result == null)
        {
            return NotFound();
        }
        return Ok(result);
    }

    /// <summary>
    /// Get aggregated usage summary for multiple discounts
    /// </summary>
    [HttpGet("discounts/usage-report")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.DiscountsReadOrReportsRead)]
    [ProducesResponseType<List<DiscountUsageSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUsageReport(
        [FromQuery] DiscountReportParameters parameters,
        CancellationToken ct = default)
    {
        var result = await discountService.GetUsageSummaryAsync(parameters, ct);
        return Ok(result);
    }

    #endregion

    #region Mapping Helpers

    private async Task<DiscountDetailDto> GetDiscountDetailAsync(Guid id, CancellationToken ct)
    {
        var discount = await discountService.GetByIdAsync(id, ct);
        return await BuildDiscountDetailAsync(discount!, ct);
    }

    private async Task<DiscountDetailDto> BuildDiscountDetailAsync(Discount discount, CancellationToken ct)
    {
        var usageCount = await discountService.GetUsageCountAsync(discount.Id, ct);
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(ct);
        var dto = MapToDetailDto(discount, usageCount, storeCurrencyCode);
        await ruleNameResolver.ResolveTargetRuleNamesAsync(dto.TargetRules, ct);
        await ruleNameResolver.ResolveEligibilityRuleNamesAsync(dto.EligibilityRules, ct);
        await ruleNameResolver.ResolveBuyXGetYTargetNamesAsync(dto.BuyXGetYConfig, ct);
        return dto;
    }

    private static List<T>? SafeDeserializeList<T>(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private DiscountListItemDto MapToListItemDto(Discount discount, int usageCount, string storeCurrencyCode)
    {
        return new DiscountListItemDto
        {
            Id = discount.Id,
            Name = discount.Name,
            Description = discount.Description,
            ShowInFeed = discount.ShowInFeed,
            Code = discount.Code,
            Status = discount.Status,
            StatusLabel = discount.Status.GetStatusLabel(),
            StatusColor = discount.Status.GetStatusColor(),
            Category = discount.Category,
            CategoryLabel = discount.Category.GetCategoryLabel(),
            Method = discount.Method,
            ValueType = discount.ValueType,
            Value = discount.Value,
            FormattedValue = discount.GetFormattedValue(currencyService, storeCurrencyCode),
            StartsAt = discount.StartsAt,
            EndsAt = discount.EndsAt,
            CurrentUsageCount = usageCount,
            TotalUsageLimit = discount.TotalUsageLimit,
            CanCombineWithProductDiscounts = discount.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = discount.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = discount.CanCombineWithShippingDiscounts,
            ApplyAfterTax = discount.ApplyAfterTax,
            MaxDiscountAmount = discount.MaxDiscountAmount,
            FirstOrderOnly = discount.FirstOrderOnly,
            AllowedChannels = discount.AllowedChannels,
            AllowedMarketIds = discount.AllowedMarketIds,
            DateCreated = discount.DateCreated
        };
    }

    private DiscountDetailDto MapToDetailDto(Discount discount, int usageCount, string storeCurrencyCode)
    {
        return new DiscountDetailDto
        {
            Id = discount.Id,
            Name = discount.Name,
            Description = discount.Description,
            ShowInFeed = discount.ShowInFeed,
            FeedPromotionName = discount.FeedPromotionName,
            Status = discount.Status,
            StatusLabel = discount.Status.GetStatusLabel(),
            StatusColor = discount.Status.GetStatusColor(),
            Category = discount.Category,
            CategoryLabel = discount.Category.GetCategoryLabel(),
            Method = discount.Method,
            Code = discount.Code,
            ValueType = discount.ValueType,
            Value = discount.Value,
            FormattedValue = discount.GetFormattedValue(currencyService, storeCurrencyCode),
            StartsAt = discount.StartsAt,
            EndsAt = discount.EndsAt,
            Timezone = discount.Timezone,
            TotalUsageLimit = discount.TotalUsageLimit,
            PerCustomerUsageLimit = discount.PerCustomerUsageLimit,
            PerOrderUsageLimit = discount.PerOrderUsageLimit,
            CurrentUsageCount = usageCount,
            RequirementType = discount.RequirementType,
            RequirementValue = discount.RequirementValue,
            CanCombineWithProductDiscounts = discount.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = discount.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = discount.CanCombineWithShippingDiscounts,
            ApplyAfterTax = discount.ApplyAfterTax,
            Priority = discount.Priority,
            DateCreated = discount.DateCreated,
            DateUpdated = discount.DateUpdated,
            CreatedBy = discount.CreatedBy,
            TargetRules = discount.TargetRules.Select(r => new DiscountTargetRuleDto
            {
                TargetType = r.TargetType,
                TargetIds = SafeDeserializeList<Guid>(r.TargetIds),
                IsExclusion = r.IsExclusion
            }).ToList(),
            EligibilityRules = discount.EligibilityRules.Select(r => new DiscountEligibilityRuleDto
            {
                EligibilityType = r.EligibilityType,
                EligibilityIds = SafeDeserializeList<Guid>(r.EligibilityIds)
            }).ToList(),
            BuyXGetYConfig = discount.BuyXGetYConfig != null ? new DiscountBuyXGetYConfigDto
            {
                BuyTriggerType = discount.BuyXGetYConfig.BuyTriggerType,
                BuyTriggerValue = discount.BuyXGetYConfig.BuyTriggerValue,
                BuyTargetType = discount.BuyXGetYConfig.BuyTargetType,
                BuyTargetIds = SafeDeserializeList<Guid>(discount.BuyXGetYConfig.BuyTargetIds),
                GetQuantity = discount.BuyXGetYConfig.GetQuantity,
                GetTargetType = discount.BuyXGetYConfig.GetTargetType,
                GetTargetIds = SafeDeserializeList<Guid>(discount.BuyXGetYConfig.GetTargetIds),
                GetValueType = discount.BuyXGetYConfig.GetValueType,
                GetValue = discount.BuyXGetYConfig.GetValue,
                SelectionMethod = discount.BuyXGetYConfig.SelectionMethod
            } : null,
            FreeShippingConfig = discount.FreeShippingConfig != null ? new DiscountFreeShippingConfigDto
            {
                CountryScope = discount.FreeShippingConfig.CountryScope,
                CountryCodes = SafeDeserializeList<string>(discount.FreeShippingConfig.CountryCodes),
                ExcludeRatesOverAmount = discount.FreeShippingConfig.ExcludeRatesOverAmount,
                ExcludeRatesOverValue = discount.FreeShippingConfig.ExcludeRatesOverValue,
                AllowedShippingOptionIds = SafeDeserializeList<Guid>(discount.FreeShippingConfig.AllowedShippingOptionIds)
            } : null,
            RuleTree = discount.RuleTree,
            CurrencyValues = discount.CurrencyValues.Count > 0 ? discount.CurrencyValues : null,
            Tiers = discount.Tiers.Count > 0 ? discount.Tiers : null,
            IsBulkCodePool = discount.IsBulkCodePool,
            RewardType = discount.RewardType,
            MaxDiscountAmount = discount.MaxDiscountAmount,
            FirstOrderOnly = discount.FirstOrderOnly,
            AllowedChannels = discount.AllowedChannels,
            AllowedMarketIds = discount.AllowedMarketIds
        };
    }

    private static CreateDiscountParameters MapToCreateParameters(CreateDiscountDto dto)
    {
        return new CreateDiscountParameters
        {
            Name = dto.Name,
            Description = dto.Description,
            ShowInFeed = dto.ShowInFeed,
            FeedPromotionName = dto.FeedPromotionName,
            Category = dto.Category,
            Method = dto.Method,
            Code = dto.Code,
            ValueType = dto.ValueType,
            Value = dto.Value,
            StartsAt = dto.StartsAt,
            EndsAt = dto.EndsAt,
            Timezone = dto.Timezone,
            TotalUsageLimit = dto.TotalUsageLimit,
            PerCustomerUsageLimit = dto.PerCustomerUsageLimit,
            PerOrderUsageLimit = dto.PerOrderUsageLimit,
            RequirementType = dto.RequirementType,
            RequirementValue = dto.RequirementValue,
            CanCombineWithProductDiscounts = dto.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = dto.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = dto.CanCombineWithShippingDiscounts,
            ApplyAfterTax = dto.ApplyAfterTax,
            Priority = dto.Priority,
            TargetRules = dto.TargetRules?.Select(r => new CreateDiscountTargetRuleParameters
            {
                TargetType = r.TargetType,
                TargetIds = r.TargetIds,
                IsExclusion = r.IsExclusion
            }).ToList(),
            EligibilityRules = dto.EligibilityRules?.Select(r => new CreateDiscountEligibilityRuleParameters
            {
                EligibilityType = r.EligibilityType,
                EligibilityIds = r.EligibilityIds
            }).ToList(),
            BuyXGetYConfig = dto.BuyXGetYConfig != null ? new CreateBuyXGetYParameters
            {
                BuyTriggerType = dto.BuyXGetYConfig.BuyTriggerType,
                BuyTriggerValue = dto.BuyXGetYConfig.BuyTriggerValue,
                BuyTargetType = dto.BuyXGetYConfig.BuyTargetType,
                BuyTargetIds = dto.BuyXGetYConfig.BuyTargetIds,
                GetQuantity = dto.BuyXGetYConfig.GetQuantity,
                GetTargetType = dto.BuyXGetYConfig.GetTargetType,
                GetTargetIds = dto.BuyXGetYConfig.GetTargetIds,
                GetValueType = dto.BuyXGetYConfig.GetValueType,
                GetValue = dto.BuyXGetYConfig.GetValue,
                SelectionMethod = dto.BuyXGetYConfig.SelectionMethod
            } : null,
            FreeShippingConfig = dto.FreeShippingConfig != null ? new CreateFreeShippingParameters
            {
                CountryScope = dto.FreeShippingConfig.CountryScope,
                CountryCodes = dto.FreeShippingConfig.CountryCodes,
                ExcludeRatesOverAmount = dto.FreeShippingConfig.ExcludeRatesOverAmount,
                ExcludeRatesOverValue = dto.FreeShippingConfig.ExcludeRatesOverValue,
                AllowedShippingOptionIds = dto.FreeShippingConfig.AllowedShippingOptionIds
            } : null,
            RuleTree = dto.RuleTree,
            CurrencyValues = dto.CurrencyValues,
            Tiers = dto.Tiers,
            IsBulkCodePool = dto.IsBulkCodePool,
            RewardType = dto.RewardType,
            MaxDiscountAmount = dto.MaxDiscountAmount,
            FirstOrderOnly = dto.FirstOrderOnly,
            AllowedChannels = dto.AllowedChannels,
            AllowedMarketIds = dto.AllowedMarketIds
        };
    }

    private static UpdateDiscountParameters MapToUpdateParameters(UpdateDiscountDto dto)
    {
        return new UpdateDiscountParameters
        {
            LoadedDateUpdated = dto.DateUpdated,
            Name = dto.Name,
            Description = dto.Description,
            ShowInFeed = dto.ShowInFeed,
            FeedPromotionName = dto.FeedPromotionName,
            Code = dto.Code,
            ValueType = dto.ValueType,
            Value = dto.Value,
            StartsAt = dto.StartsAt,
            EndsAt = dto.EndsAt,
            ClearEndsAt = dto.ClearEndsAt,
            Timezone = dto.Timezone,
            TotalUsageLimit = dto.TotalUsageLimit,
            ClearTotalUsageLimit = dto.ClearTotalUsageLimit,
            PerCustomerUsageLimit = dto.PerCustomerUsageLimit,
            ClearPerCustomerUsageLimit = dto.ClearPerCustomerUsageLimit,
            PerOrderUsageLimit = dto.PerOrderUsageLimit,
            ClearPerOrderUsageLimit = dto.ClearPerOrderUsageLimit,
            RequirementType = dto.RequirementType,
            RequirementValue = dto.RequirementValue,
            CanCombineWithProductDiscounts = dto.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = dto.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = dto.CanCombineWithShippingDiscounts,
            ApplyAfterTax = dto.ApplyAfterTax,
            Priority = dto.Priority,
            TargetRules = dto.TargetRules?.Select(r => new CreateDiscountTargetRuleParameters
            {
                TargetType = r.TargetType,
                TargetIds = r.TargetIds,
                IsExclusion = r.IsExclusion
            }).ToList(),
            EligibilityRules = dto.EligibilityRules?.Select(r => new CreateDiscountEligibilityRuleParameters
            {
                EligibilityType = r.EligibilityType,
                EligibilityIds = r.EligibilityIds
            }).ToList(),
            BuyXGetYConfig = dto.BuyXGetYConfig != null ? new CreateBuyXGetYParameters
            {
                BuyTriggerType = dto.BuyXGetYConfig.BuyTriggerType,
                BuyTriggerValue = dto.BuyXGetYConfig.BuyTriggerValue,
                BuyTargetType = dto.BuyXGetYConfig.BuyTargetType,
                BuyTargetIds = dto.BuyXGetYConfig.BuyTargetIds,
                GetQuantity = dto.BuyXGetYConfig.GetQuantity,
                GetTargetType = dto.BuyXGetYConfig.GetTargetType,
                GetTargetIds = dto.BuyXGetYConfig.GetTargetIds,
                GetValueType = dto.BuyXGetYConfig.GetValueType,
                GetValue = dto.BuyXGetYConfig.GetValue,
                SelectionMethod = dto.BuyXGetYConfig.SelectionMethod
            } : null,
            FreeShippingConfig = dto.FreeShippingConfig != null ? new CreateFreeShippingParameters
            {
                CountryScope = dto.FreeShippingConfig.CountryScope,
                CountryCodes = dto.FreeShippingConfig.CountryCodes,
                ExcludeRatesOverAmount = dto.FreeShippingConfig.ExcludeRatesOverAmount,
                ExcludeRatesOverValue = dto.FreeShippingConfig.ExcludeRatesOverValue,
                AllowedShippingOptionIds = dto.FreeShippingConfig.AllowedShippingOptionIds
            } : null,
            RuleTree = dto.RuleTree,
            ClearRuleTree = dto.ClearRuleTree,
            CurrencyValues = dto.CurrencyValues,
            ClearCurrencyValues = dto.ClearCurrencyValues,
            Tiers = dto.Tiers,
            ClearTiers = dto.ClearTiers,
            IsBulkCodePool = dto.IsBulkCodePool,
            RewardType = dto.RewardType,
            MaxDiscountAmount = dto.MaxDiscountAmount,
            ClearMaxDiscountAmount = dto.ClearMaxDiscountAmount,
            FirstOrderOnly = dto.FirstOrderOnly,
            AllowedChannels = dto.AllowedChannels,
            ClearAllowedChannels = dto.ClearAllowedChannels,
            AllowedMarketIds = dto.AllowedMarketIds,
            ClearAllowedMarketIds = dto.ClearAllowedMarketIds
        };
    }

    #endregion
}
