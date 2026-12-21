using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for Multi-Store management, domain bindings, catalog/warehouse scoping, and provider overrides.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class StoresApiController(
    IMerchelloMultiStoreService multiStoreService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    ICurrencyService currencyService,
    IAuthorizationHelper? authorizationHelper = null,
    IUserGroupService? userGroupService = null,
    IContentService? contentService = null,
    IUmbracoContextFactory? umbracoContextFactory = null) : MerchelloApiControllerBase
{
    private IUser? GetCurrentBackOfficeUser()
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return null;
        }

        if (backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser is { } user)
        {
            return user;
        }

        if (authorizationHelper != null &&
            User?.Identity?.IsAuthenticated == true &&
            authorizationHelper.TryGetUmbracoUser(User, out var authUser))
        {
            return authUser;
        }

        return null;
    }

    private async Task<(MerchelloStore? Store, IActionResult? Denied)> RequireStoreAccessAsync(
        Guid storeId,
        CancellationToken ct)
    {
        var store = await multiStoreService.GetStoreByIdAsync(storeId, ct);
        if (store == null)
        {
            return (null, NotFound());
        }

        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.HasStoreAccess(currentUser, store))
        {
            return (null, Forbid());
        }

        return (store, null);
    }

    /// <summary>
    /// Returns the stores accessible to the currently authenticated Backoffice user for the sidebar Store Switcher.
    /// </summary>
    [HttpGet("stores/accessible")]
    [ProducesResponseType<AccessibleStoresResponseDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAccessibleStores(CancellationToken ct = default)
    {
        var activeStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        var currentUser = GetCurrentBackOfficeUser();
        var accessible = currentUser != null
            ? permissionEvaluator.FilterAccessibleStores(currentUser, activeStores)
            : [];

        var defaultStore = accessible.FirstOrDefault(s => s.IsDefault) ?? accessible.FirstOrDefault();

        return Ok(new AccessibleStoresResponseDto
        {
            IsMultiStore = activeStores.Count > 1,
            CanSwitchStores = accessible.Count > 1,
            CanViewAllStores = accessible.Count > 1 || (currentUser != null && permissionEvaluator.IsAdministrator(currentUser)),
            HasAccessToAllActiveStores = activeStores.Count <= 1 ||
                                         accessible.Count >= activeStores.Count ||
                                         (currentUser != null && permissionEvaluator.IsAdministrator(currentUser)),
            DefaultStoreId = defaultStore?.Id,
            Stores = accessible.Select(MapSummary).ToList()
        });
    }

    [HttpGet("stores")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<StoreSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStores([FromQuery] bool includeInactive = true, CancellationToken ct = default)
    {
        // Always ensure the default store exists so single-store installs see their default store
        // and can configure domains or clone settings when adding a second store.
        await multiStoreService.EnsureDefaultStoreExistsAsync(ct);

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive, ct);
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null)
        {
            return Forbid();
        }

        stores = permissionEvaluator.FilterAccessibleStores(currentUser, stores).ToList();

        return Ok(stores.Select(MapSummary).ToList());
    }

    /// <summary>
    /// Returns Umbraco User Groups and Umbraco root content nodes for friendly pickers in Store management.
    /// </summary>
    [HttpGet("stores/options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<StoreManagementOptionsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStoreManagementOptions(CancellationToken ct = default)
    {
        if (GetCurrentBackOfficeUser() == null)
        {
            return Forbid();
        }

        var dto = new StoreManagementOptionsDto();

        if (userGroupService != null)
        {
            var groupsPage = await userGroupService.GetAllAsync(0, 200);
            dto.UserGroups = groupsPage.Items
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new StoreUserGroupOptionDto
                {
                    Key = g.Key,
                    Alias = g.Alias,
                    Name = string.IsNullOrWhiteSpace(g.Name) ? g.Alias : g.Name
                })
                .ToList();
        }

        if (contentService != null)
        {
            var rootContent = contentService.GetRootContent()
                .Where(c => !c.Trashed)
                .OrderBy(c => c.SortOrder)
                .ToList();

            if (rootContent.Count > 0)
            {
                Umbraco.Cms.Core.UmbracoContextReference? contextRef = null;
                try
                {
                    contextRef = umbracoContextFactory?.EnsureUmbracoContext();
                    var publishedCache = contextRef?.UmbracoContext.Content;
                    dto.UmbracoRoots = rootContent
                        .Select(c =>
                        {
                            var published = publishedCache?.GetById(c.Key);
                            return new StoreUmbracoRootOptionDto
                            {
                                Key = c.Key,
                                Name = string.IsNullOrWhiteSpace(c.Name) ? c.Key.ToString() : c.Name,
                                Url = published?.Url()
                            };
                        })
                        .ToList();
                }
                finally
                {
                    contextRef?.Dispose();
                }
            }
        }

        return Ok(dto);
    }

    [HttpGet("stores/{storeId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<StoreDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStore(Guid storeId, CancellationToken ct = default)
    {
        var (store, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null || store == null)
        {
            return denied ?? NotFound();
        }

        var productIds = await multiStoreService.GetStoreProductIdsAsync(store.Id, ct);
        var assignedProductsTask = multiStoreService.GetStoreAssignedProductsAsync(store.Id, ct);
        var assignedProducts = assignedProductsTask != null ? await assignedProductsTask : [];
        var warehouseIds = await multiStoreService.GetStoreWarehouseIdsAsync(store.Id, ct);
        var providerOverrides = await multiStoreService.GetStoreProviderOverridesAsync(store.Id, ct);

        return Ok(MapDetail(store, productIds, assignedProducts, warehouseIds, providerOverrides));
    }

    [HttpPost("stores")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreSummaryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateStore([FromBody] CreateStoreDto dto, CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        if (dto.CloneFromStoreId.HasValue)
        {
            var (_, cloneDenied) = await RequireStoreAccessAsync(dto.CloneFromStoreId.Value, ct);
            if (cloneDenied != null)
            {
                return cloneDenied;
            }
        }

        var result = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = dto.DisplayName,
            StoreKey = dto.StoreKey,
            StoreCurrencyCode = dto.StoreCurrencyCode,
            DefaultShippingCountry = dto.DefaultShippingCountry,
            StoreMode = dto.StoreMode,
            CloneFromStoreId = dto.CloneFromStoreId,
            UmbracoRootKey = dto.UmbracoRootKey,
            Hostname = dto.Hostname,
            PathPrefix = dto.PathPrefix,
            Culture = dto.Culture
        }, ct);

        if (CrudError(result) is { } err)
        {
            return err;
        }

        var summary = MapSummary(result.ResultObject!);
        return Created($"/umbraco/api/v1/stores/{summary.Id}", summary);
    }

    [HttpPut("stores/{storeId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> UpdateStoreMetadata(
        Guid storeId,
        [FromBody] UpdateStoreMetadataDto dto,
        CancellationToken ct = default)
    {
        var (store, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null || store == null)
        {
            return denied ?? NotFound();
        }

        // Prevent non-admin privilege escalation: restrict AllowedUserGroupKeys mutations, IsDefault promotion and
        // archiving/reactivating (IsActive changes, like ArchiveStore) to Administrators
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null)
        {
            return Forbid();
        }

        var isPromotingToDefault = dto.IsDefault && !store.IsDefault;
        var isChangingActiveState = dto.IsActive != store.IsActive;
        if ((dto.AllowedUserGroupKeys != null || isPromotingToDefault || isChangingActiveState) &&
            !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var result = await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = storeId,
            DisplayName = dto.DisplayName,
            IsActive = dto.IsActive,
            IsDefault = dto.IsDefault,
            SortOrder = dto.SortOrder,
            StoreMode = dto.StoreMode,
            AllowedUserGroupKeys = dto.AllowedUserGroupKeys
        }, ct);

        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(MapSummary(result.ResultObject!));
    }

    [HttpDelete("stores/{storeId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ArchiveStore(Guid storeId, CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var result = await multiStoreService.ArchiveStoreAsync(storeId, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpPut("stores/{storeId:guid}/domains")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<List<StoreDomainDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SetStoreDomains(
        Guid storeId,
        [FromBody] List<StoreDomainInputDto> domains,
        CancellationToken ct = default)
    {
        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var inputs = (domains ?? []).Select(d => new StoreDomainInput
        {
            UmbracoRootKey = d.UmbracoRootKey,
            Hostname = d.Hostname,
            PathPrefix = d.PathPrefix,
            Culture = d.Culture,
            IsPrimary = d.IsPrimary
        }).ToList();

        var result = await multiStoreService.SetStoreDomainsAsync(storeId, inputs, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject!.Select(MapDomain).ToList());
    }

    [HttpPut("stores/{storeId:guid}/catalog")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SetStoreCatalog(
        Guid storeId,
        [FromBody] UpdateStoreCatalogDto dto,
        CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var result = await multiStoreService.SetStoreProductsAsync(
            storeId,
            dto.RestrictCatalogToAssignedProducts,
            dto.ProductRootIds ?? [],
            ct);

        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpPut("stores/{storeId:guid}/warehouses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SetStoreWarehouses(
        Guid storeId,
        [FromBody] UpdateStoreWarehousesDto dto,
        CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            return Forbid();
        }

        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var result = await multiStoreService.SetStoreWarehousesAsync(
            storeId,
            dto.RestrictWarehousesToAssigned,
            dto.WarehouseIds ?? [],
            ct);

        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpGet("stores/{storeId:guid}/providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<List<StoreProviderOverrideSummaryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetStoreProviderOverrides(Guid storeId, CancellationToken ct = default)
    {
        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var items = await multiStoreService.GetStoreProviderOverridesAsync(storeId, ct);
        return Ok(items);
    }

    [HttpDelete("stores/{storeId:guid}/providers/{providerType}/{providerKey}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> RevertProviderOverride(
        Guid storeId,
        string providerType,
        string providerKey,
        CancellationToken ct = default)
    {
        var (_, denied) = await RequireStoreAccessAsync(storeId, ct);
        if (denied != null)
        {
            return denied;
        }

        var result = await multiStoreService.RevertProviderOverrideAsync(storeId, providerType, providerKey, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpGet("products/{productRootId:guid}/stores")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogRead)]
    [ProducesResponseType<List<Guid>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductStores(Guid productRootId, CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null)
        {
            return Forbid();
        }

        var ids = await multiStoreService.GetProductStoreIdsAsync(productRootId, ct);
        if (!permissionEvaluator.IsAdministrator(currentUser))
        {
            var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            var accessibleIds = allStores
                .Where(s => permissionEvaluator.HasStoreAccess(currentUser, s))
                .Select(s => s.Id)
                .ToHashSet();
            ids = ids.Where(id => accessibleIds.Contains(id)).ToList();
        }

        return Ok(ids);
    }

    [HttpPut("products/{productRootId:guid}/stores")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> UpdateProductStores(
        Guid productRootId,
        [FromBody] UpdateProductStoresDto dto,
        CancellationToken ct = default)
    {
        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null)
        {
            return Forbid();
        }

        var requestedStoreIds = (dto.StoreIds ?? []).Distinct().ToList();

        if (!permissionEvaluator.IsAdministrator(currentUser))
        {
            var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            var accessibleStores = allStores
                .Where(s => permissionEvaluator.HasStoreAccess(currentUser, s))
                .ToList();
            var accessibleIds = accessibleStores
                .Select(s => s.Id)
                .ToHashSet();

            var existingIds = (await multiStoreService.GetProductStoreIdsAsync(productRootId, ct)).ToHashSet();

            // Non-admins may only re-assign products already visible in at least one of their accessible stores
            var isProductAccessible = accessibleStores.Any(s =>
                !s.RestrictCatalogToAssignedProducts || existingIds.Contains(s.Id));
            if (!isProductAccessible)
            {
                return Forbid();
            }

            if (requestedStoreIds.Any(id => !accessibleIds.Contains(id)))
            {
                return Forbid();
            }

            // Preserve store assignments for stores the caller cannot access
            var inaccessibleExisting = existingIds.Where(id => !accessibleIds.Contains(id));
            requestedStoreIds = requestedStoreIds.Concat(inaccessibleExisting).Distinct().ToList();
        }

        var result = await multiStoreService.SetProductStoreAssignmentsAsync(productRootId, requestedStoreIds, ct);
        if (CrudError(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    private StoreSummaryDto MapSummary(MerchelloStore s)
    {
        var currencyCode = string.IsNullOrWhiteSpace(s.StoreCurrencyCode) ? "USD" : s.StoreCurrencyCode;
        var currencyInfo = currencyService.GetCurrency(currencyCode);
        return new StoreSummaryDto
        {
            Id = s.Id,
            StoreKey = s.StoreKey,
            DisplayName = !string.IsNullOrWhiteSpace(s.DisplayName)
                ? s.DisplayName
                : (!string.IsNullOrWhiteSpace(s.StoreName)
                    ? s.StoreName
                    : (s.IsDefault || string.Equals(s.StoreKey, Core.Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase)
                        ? "Default Store"
                        : s.StoreKey)),
            StoreCurrencyCode = currencyCode,
            StoreCurrencySymbol = currencyInfo.Symbol,
            DefaultShippingCountry = s.DefaultShippingCountry,
            StoreMode = s.StoreMode,
            IsDefault = s.IsDefault,
            IsActive = s.IsActive,
            SortOrder = s.SortOrder,
            DomainCount = s.Domains?.Count ?? 0,
            DomainSummaries = BuildDomainSummaries(s.Domains),
            RestrictCatalogToAssignedProducts = s.RestrictCatalogToAssignedProducts,
            RestrictWarehousesToAssigned = s.RestrictWarehousesToAssigned,
            AllowedUserGroupKeys = s.AllowedUserGroupKeys?.ToList() ?? [],
            DateCreatedUtc = s.DateCreatedUtc,
            DateUpdatedUtc = s.DateUpdatedUtc
        };
    }

    private StoreDetailDto MapDetail(
        MerchelloStore s,
        List<Guid> productIds,
        List<StoreAssignedProductSummaryDto> assignedProducts,
        List<Guid> warehouseIds,
        List<StoreProviderOverrideSummaryDto> providerOverrides)
    {
        var summary = MapSummary(s);
        return new StoreDetailDto
        {
            Id = summary.Id,
            StoreKey = summary.StoreKey,
            DisplayName = summary.DisplayName,
            StoreCurrencyCode = summary.StoreCurrencyCode,
            StoreCurrencySymbol = summary.StoreCurrencySymbol,
            DefaultShippingCountry = summary.DefaultShippingCountry,
            StoreMode = summary.StoreMode,
            IsDefault = summary.IsDefault,
            IsActive = summary.IsActive,
            SortOrder = summary.SortOrder,
            DomainCount = summary.DomainCount,
            DomainSummaries = summary.DomainSummaries,
            RestrictCatalogToAssignedProducts = summary.RestrictCatalogToAssignedProducts,
            RestrictWarehousesToAssigned = summary.RestrictWarehousesToAssigned,
            AllowedUserGroupKeys = summary.AllowedUserGroupKeys,
            DateCreatedUtc = summary.DateCreatedUtc,
            DateUpdatedUtc = summary.DateUpdatedUtc,
            StoreName = s.StoreName,
            StoreEmail = s.StoreEmail,
            StoreWebsiteUrl = s.StoreWebsiteUrl,
            Domains = s.Domains?.Select(MapDomain).ToList() ?? [],
            AssignedProductRootIds = productIds,
            AssignedProducts = assignedProducts,
            AssignedWarehouseIds = warehouseIds,
            ProviderOverrides = providerOverrides
        };
    }

    private static List<string> BuildDomainSummaries(ICollection<MerchelloStoreDomain>? domains)
    {
        if (domains == null || domains.Count == 0)
        {
            return [];
        }

        List<string> results = [];
        foreach (var domain in domains.OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Hostname).ThenBy(d => d.PathPrefix))
        {
            var host = string.IsNullOrWhiteSpace(domain.Hostname) || string.Equals(domain.Hostname.Trim(), "*", StringComparison.Ordinal)
                ? null
                : domain.Hostname.Trim();
            var prefix = string.IsNullOrWhiteSpace(domain.PathPrefix)
                ? null
                : "/" + domain.PathPrefix.Trim().Trim('/');

            string label;
            if (!string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(prefix))
            {
                label = $"{host}{prefix}";
            }
            else if (!string.IsNullOrEmpty(host))
            {
                label = host;
            }
            else if (!string.IsNullOrEmpty(prefix))
            {
                label = prefix;
            }
            else if (domain.UmbracoRootKey.HasValue)
            {
                label = "Umbraco root";
            }
            else
            {
                continue;
            }

            if (!results.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(label);
            }
        }

        return results;
    }

    private static StoreDomainDto MapDomain(MerchelloStoreDomain d) =>
        new()
        {
            Id = d.Id,
            StoreId = d.StoreId,
            UmbracoRootKey = d.UmbracoRootKey,
            Hostname = d.Hostname,
            PathPrefix = d.PathPrefix,
            Culture = d.Culture,
            IsPrimary = d.IsPrimary
        };
}
