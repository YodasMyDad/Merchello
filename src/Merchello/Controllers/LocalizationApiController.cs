using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for Multi-Language configuration and entity translation CRUD (P4.3).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class LocalizationApiController(
    ICatalogLocalizationService catalogLocalizationService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    /// <summary>Collections and filters are shared by every store, so their translations are too.</summary>
    private Task<bool> CanMutateGlobalCatalogAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    /// <summary>
    /// Returns Umbraco's configured languages for the Merchello.Condition.MultiLanguage manifest condition.
    /// </summary>
    [HttpGet("localization/languages")]
    [ProducesResponseType<LanguagesOverviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLanguages(CancellationToken ct = default)
    {
        var overview = await catalogLocalizationService.GetConfiguredLanguagesAsync(ct);
        return Ok(overview);
    }

    [HttpGet("localization/products/{productRootId:guid}/cultures")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductTranslatedCultures(Guid productRootId, CancellationToken ct = default)
    {
        var cultures = await catalogLocalizationService.GetTranslatedCulturesForProductRootAsync(productRootId, ct);
        return Ok(cultures);
    }

    [HttpGet("localization/products/{productRootId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<ProductRootTranslationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductTranslation(Guid productRootId, string culture, CancellationToken ct = default)
    {
        var dto = await catalogLocalizationService.GetProductRootTranslationAsync(productRootId, culture, ct);
        return Ok(dto ?? new ProductRootTranslationDto { ProductRootId = productRootId, Culture = culture });
    }

    [HttpPut("localization/products/{productRootId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<ProductRootTranslationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProductTranslation(
        Guid productRootId,
        string culture,
        [FromBody] ProductRootTranslationDto dto,
        CancellationToken ct = default)
    {
        dto.ProductRootId = productRootId;
        dto.Culture = culture;
        var result = await catalogLocalizationService.SaveProductRootTranslationAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }

    [HttpGet("localization/collections/{collectionId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCollectionTranslation(Guid collectionId, string culture, CancellationToken ct = default)
    {
        var dto = await catalogLocalizationService.GetCollectionTranslationAsync(collectionId, culture, ct);
        return Ok(dto ?? new SimpleEntityTranslationDto { EntityId = collectionId, Culture = culture });
    }

    [HttpPut("localization/collections/{collectionId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SaveCollectionTranslation(
        Guid collectionId,
        string culture,
        [FromBody] SimpleEntityTranslationDto dto,
        CancellationToken ct = default)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        dto.EntityId = collectionId;
        dto.Culture = culture;
        var result = await catalogLocalizationService.SaveCollectionTranslationAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }

    [HttpGet("localization/filters/{filterId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFilterTranslation(Guid filterId, string culture, CancellationToken ct = default)
    {
        var dto = await catalogLocalizationService.GetFilterTranslationAsync(filterId, culture, ct);
        return Ok(dto ?? new SimpleEntityTranslationDto { EntityId = filterId, Culture = culture });
    }

    [HttpPut("localization/filters/{filterId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SaveFilterTranslation(
        Guid filterId,
        string culture,
        [FromBody] SimpleEntityTranslationDto dto,
        CancellationToken ct = default)
    {
        if (!await CanMutateGlobalCatalogAsync(ct))
        {
            return Forbid();
        }

        dto.EntityId = filterId;
        dto.Culture = culture;
        var result = await catalogLocalizationService.SaveFilterTranslationAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }

    [HttpGet("localization/shipping-options/{shippingOptionId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetShippingOptionTranslation(Guid shippingOptionId, string culture, CancellationToken ct = default)
    {
        var dto = await catalogLocalizationService.GetShippingOptionTranslationAsync(shippingOptionId, culture, ct);
        return Ok(dto ?? new SimpleEntityTranslationDto { EntityId = shippingOptionId, Culture = culture });
    }

    [HttpPut("localization/shipping-options/{shippingOptionId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<SimpleEntityTranslationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveShippingOptionTranslation(
        Guid shippingOptionId,
        string culture,
        [FromBody] SimpleEntityTranslationDto dto,
        CancellationToken ct = default)
    {
        dto.EntityId = shippingOptionId;
        dto.Culture = culture;
        var result = await catalogLocalizationService.SaveShippingOptionTranslationAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }

    [HttpGet("localization/emails/{emailConfigurationId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailConfigurationTranslationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetEmailTranslation(Guid emailConfigurationId, string culture, CancellationToken ct = default)
    {
        var dto = await catalogLocalizationService.GetEmailTranslationAsync(emailConfigurationId, culture, ct);
        return Ok(dto ?? new EmailConfigurationTranslationDto { EmailConfigurationId = emailConfigurationId, Culture = culture });
    }

    [HttpPut("localization/emails/{emailConfigurationId:guid}/translations/{culture}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailConfigurationTranslationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveEmailTranslation(
        Guid emailConfigurationId,
        string culture,
        [FromBody] EmailConfigurationTranslationDto dto,
        CancellationToken ct = default)
    {
        dto.EmailConfigurationId = emailConfigurationId;
        dto.Culture = culture;
        var result = await catalogLocalizationService.SaveEmailTranslationAsync(dto, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }
}
