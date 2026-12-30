---
description: Run built-in Merchello configuration and catalog health checks to detect go-live readiness issues, missing warehouses, unpublished variants, and missing product media.
---

# Health Checks

Merchello ships built-in operational and catalog health checks that detect go-live configuration issues (missing `DownloadTokenSecret`, `InstallSeedData` enabled outside Development, test-mode payment providers, redundant merchant keys in `appsettings.json`) as well as data quality issues (missing warehouses, unavailable products, missing images, and missing option media), linking directly to the affected backoffice editors.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/health-checks</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Health Checks Dashboard](../assets/screenshots/backoffice-health-checks.png){ loading=lazy }

<figcaption><strong>Health Checks Dashboard:</strong> Run all diagnostics in one click to surface go-live configuration issues, missing warehouses, unpublished variants, or missing imagery with direct links to fix each item.</figcaption>
</figure>

## Built-In Health Checks

All checks run from the **Health Checks** dashboard in the Merchello backoffice section (`SortOrder` ascending):

| Alias | Name | Sort | Failure Status | What It Checks |
| --- | --- | ---: | --- | --- |
| `store-configuration-readiness` | Store Configuration & Go-Live Readiness | `50` | `Error` / `Warning` | Missing/short `DownloadTokenSecret` with digital products (`Error`), `InstallSeedData` enabled outside Development (`Warning`), enabled non-manual payment providers in Test Mode outside Development (`Warning`), store providers whose saved settings cannot be read (`Error`), store providers that an older version saved without settings while the global settings differ (`Warning`, also logged once when the site starts, see [Multi-Store](../global-commerce/multi-store.md)), a payment provider whose gateway no longer accepts the saved settings (`Error`, currently checked for the Admin API access token of Shop Pay), more than one default store (`Error`), and redundant merchant settings in `appsettings.json` once DB store settings exist (`Warning`) |
| `v1-upgrade-readiness` | v1 to v2 Upgrade Readiness | `60` | `Error` / `Warning` | Audits v1 → v2 breaking changes (non-Admin section permissions, plaintext secrets, paused/legacy unpaid invoices, WorldPay/Stripe/Mollie/Braintree/SFTP hardening, outbound webhooks, Data Protection, and custom `Views/Checkout` / `Views/Emails` overrides) and links to the Upgrade Assistant |
| `usync-store-configuration` | uSync Store Configuration Files | `70` | `Error` / `Warning` | Only with `Umbraco.Community.Merchello.uSync`: Merchello's uSync files that an import would refuse and failures of the last import on this server (`Error`), and files that differ from the database and were not imported at start-up (`Warning`) (see [Config Sync](../extending/config-sync-and-devops.md#integrity-check)) |
| `products-missing-warehouses` | Products Missing Warehouses | `100` | `Error` | Physical products (`!IsDigitalProduct`) with no warehouse assigned *(in **Simple Mode**, summaries adapt to "shipping location" wording — e.g. "missing a shipping location" / "linked to your store's shipping location")* |
| `unpublished-products` | Unpublished Products | `200` | `Warning` | Products/variants where `!AvailableForPurchase \|\| !CanPurchase` (links directly to the variant) |
| `products-missing-images` | Products Missing Images | `300` | `Warning` | Product roots with no `RootImages` and no variant `Images` |
| `option-values-missing-media` | Option Values Missing Images | `400` | `Warning` | Options with `OptionUiAlias == "image"` whose values have `MediaKey == null` |

**Statuses (`HealthCheckStatus`):** `Success` (no issues), `Warning` (non-critical quality issue), `Error` (critical store functionality issue).

**Multi-store scoping:** Five of the built-in checks (`store-configuration-readiness`, `products-missing-warehouses`, `unpublished-products`, `products-missing-images`, and `option-values-missing-media`) honor the active `IStoreContext`, scoping catalog/warehouse/settings diagnostics to the selected store (via the Backoffice store switcher or `X-Merchello-Store`). `v1-upgrade-readiness` and `usync-store-configuration` are installation-wide.

!!! tip "When to run"
    Run health checks after bulk CSV imports, migrations, or large catalog updates to catch configuration gaps early.

## Backoffice API

All endpoints require an authenticated Umbraco backoffice session (or scoped M2M Admin API key) with **Merchello** section access (`MerchelloAuthorizationPolicies.SectionAccessMerchello`) and **`MerchelloAuthorizationPolicies.SettingsRead`** (`Merchello.Settings.Read`). Source: [HealthChecksApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/HealthChecksApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/health-checks` | List metadata for all discovered health checks (`alias`, `name`, `description`, `icon`, `sortOrder`) |
| `POST` | `/umbraco/api/v1/health-checks/{alias}/run` | Execute a check and return status, summary, and `affectedCount` (`404` if unknown alias) |
| `GET` | `/umbraco/api/v1/health-checks/{alias}/details?page=1&pageSize=25` | Paginated list of affected items (`page < 1` clamps to `1`; `pageSize < 1` defaults to `25`, capped at `MaxPageSize = 200`) |

Example `POST /umbraco/api/v1/health-checks/products-missing-images/run` response:

```json
{
  "alias": "products-missing-images",
  "name": "Products Missing Images",
  "description": "Products without any images may display poorly on the storefront.",
  "icon": "icon-picture",
  "status": "warning",
  "summary": "12 products without any images.",
  "affectedCount": 12
}
```

Example `GET /umbraco/api/v1/health-checks/products-missing-images/details?page=1&pageSize=25` response:

```json
{
  "items": [
    {
      "id": "a1b2c3d4-...",
      "name": "Blue Widget",
      "description": null,
      "editPath": "section/merchello/workspace/merchello-products/edit/products/a1b2c3d4-...",
      "imageUrl": null
    }
  ],
  "page": 1,
  "pageSize": 25,
  "totalItems": 12,
  "totalPages": 1
}
```

## Building a Custom Health Check

Implement [`IHealthCheck`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/HealthChecks/Interfaces/IHealthCheck.cs) (`Merchello.Core.HealthChecks.Interfaces`). Model types (`HealthCheckMetadata`, `HealthCheckResult`, `HealthCheckDetailPage`, `HealthCheckDetailItem`, `HealthCheckStatus`) live in namespace `Merchello.Core.HealthChecks`.

```csharp
using Merchello.Core.Data;
using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;

public class ProductsWithoutDescriptionHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IHealthCheck
{
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "products-without-description",
        Name = "Products Without Description",
        Description = "Products missing a description may perform poorly in search.",
        Icon = "icon-document",
        SortOrder = 500,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var count = await CountMissingDescriptionsAsync(ct);
        return count == 0
            ? new HealthCheckResult { Status = HealthCheckStatus.Success, Summary = "All products have descriptions." }
            : new HealthCheckResult { Status = HealthCheckStatus.Warning, Summary = $"{count} product(s) without descriptions.", AffectedCount = count };
    }

    public async Task<HealthCheckDetailPage> GetDetailPageAsync(int page, int pageSize, CancellationToken ct = default)
    {
        // Query affected items and return paginated HealthCheckDetailItem records with EditPath
    }
}
```

**Auto-discovery (no DI registration needed):** [`HealthCheckService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/HealthChecks/Services/HealthCheckService.cs) resolves all `IHealthCheck` implementations through [`ExtensionManager`](../extending/extension-manager.md) (with constructor DI via `IServiceProvider`). If your check lives in an external assembly not yet loaded at startup, pass that assembly to `AddMerchello(pluginAssemblies)`.

## Key Files

| File | Role |
| --- | --- |
| `src/Merchello.Core/HealthChecks/Interfaces/IHealthCheck.cs` | Health check contract |
| `src/Merchello.Core/HealthChecks/Models/` | `HealthCheckMetadata`, `HealthCheckResult`, `HealthCheckDetailPage`, `HealthCheckDetailItem`, `HealthCheckStatus` |
| `src/Merchello.Core/HealthChecks/Services/HealthCheckService.cs` | Discovers and runs checks via `ExtensionManager` |
| `src/Merchello.Core/HealthChecks/BuiltIn/` | 6 built-in configuration, upgrade readiness, and catalog health checks |
| `src/Merchello/Controllers/HealthChecksApiController.cs` | Admin API (`/umbraco/api/v1/health-checks`) |

## Related Topics

- [Products Overview](../products/products-overview.md)
- [Store Settings](../store-configuration/store-settings.md)
- [Extension Manager](../extending/extension-manager.md)
