---
title: Environment Config Sync, uSync & Umbraco Deploy
description: Synchronize deterministic, zero-PII, zero-secret Merchello store configuration across Dev, Staging, and Production using built-in JSON Config Sync, uSync, or Umbraco Deploy.
---

# Environment Config Sync, uSync &amp; Umbraco Deploy

Promoting store settings, tax groups, regional markets, custom order statuses, document templates, and email configurations from Dev &rarr; Staging &rarr; Production shouldn't require manual clicking in every environment—and must **never** leak customer PII or encrypted payment API keys into Git.

Merchello provides **three tightly integrated DevOps layers** built on a single deterministic, zero-PII, zero-secret engine (`IStoreConfigSyncService`):

1. **Built-In Backoffice JSON Config Sync** (`Configuration & Developer > Store Settings > Config Sync` + REST API)
2. **`Umbraco.Community.Merchello.uSync`** (Git folder sync under `uSync/v17/Merchello/*`, `uSync/v18/Merchello/*`, or `uSync/v19/Merchello/*` per Umbraco major line)
3. **`Umbraco.Community.Merchello.Deploy`** (Umbraco Cloud / Deploy `umb://merchello-store-config/{guid}` UDI artifacts)

## Dev &rarr; Staging &rarr; Prod Sync Pipeline

```mermaid
flowchart LR
    Dev["Dev Environment\nStore Settings, Markets, Tax Groups,\nStatuses, Document &amp; Email Templates"] --> Engine["IStoreConfigSyncService\nZero-PII &amp; Zero-Secret Snapshot\n(Provider SettingsJson NEVER exported)"]
    Engine --> JSON["Store Settings &gt; Config Sync<br/>Export / Dry-Run Diff Table / Apply"]
    Engine --> USync["Umbraco.Community.Merchello.uSync\nuSync/v{17,18,19}/Merchello/{storeKey}.json + .config"]
    Engine --> Deploy["Umbraco.Community.Merchello.Deploy\numb://merchello-store-config/{guid}\nSHA-256 Artifact Hash"]
    JSON --> Prod["Staging / Production\nIdempotent GUID/Alias Upsert\n+ Cache Invalidation"]
    USync --> Prod
    Deploy --> Prod
```

## Security Guarantees (Always Enforced)

| Included in Config Snapshots | Strictly Excluded (Never Exported) |
| --- | --- |
| Store calculation &amp; display settings (currency, gross/net tax, rounding, invoice prefix/template) | Customer records, addresses, emails, or any PII |
| Tax Groups &amp; Regional Tax Rates | Orders, Invoices, Baskets, Payments, Draft Orders, Gift Cards, Subscriptions |
| Markets &amp; Country Assignments | Encrypted `ProviderConfiguration.SettingsJson` (API keys, webhook secrets, passwords) |
| Custom Order Sub-Statuses | OAuth grants, MCP API keys, or Download Token secrets |
| Document Templates &amp; Email Templates | |
| Non-secret Provider Metadata (`ProviderKey`, `DisplayName`, `IsEnabled`, `SortOrder`) | |

## Merchant Setup (Backoffice First)

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root?tab=config-sync</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Environment Config Sync in Store Settings](../assets/screenshots/backoffice-config-sync.png){ loading=lazy }

<figcaption><strong>Zero-Secret Config Sync:</strong> Export deterministic JSON snapshots, paste or load a file on Staging/Production, inspect the dry-run diff table, and apply idempotently.</figcaption>
</figure>

1. Open **Merchello &gt; Store Settings &gt; Config Sync**.
2. Click **Export Snapshot to Editor** or **Download `.json`** to capture the active store's deterministic snapshot.
3. On the target environment, paste the JSON or click **Load `.json` File**, then click **Preview Dry-Run Diff**.
4. Review every `Create`, `Update`, and `Unchanged` row in the diff table before clicking **Apply Import** (gated on `Merchello.Settings.Write`).

## Agency DevOps Setup (`uSync` &amp; `Umbraco Deploy`)

### Option A: `Umbraco.Community.Merchello.uSync`

```bash
dotnet add package Umbraco.Community.Merchello.uSync
```

`MerchelloUSyncComposer` automatically registers `IMerchelloUSyncService` and hooks `uSyncExportCompletedNotification` / `uSyncImportCompletedNotification`. Whenever you run a uSync export or import, Merchello writes/reads deterministic `{storeKey}.json` + `{storeKey}.config` XML manifests under the matching default folder (`uSync/v17/Merchello/` on `2.x`, `uSync/v18/Merchello/` on `3.x`, and `uSync/v19/Merchello/` on `4.x`; override via `Merchello:uSync:FolderPath`). Imports verify the constant-time SHA-256 digest in `{storeKey}.config` against `{storeKey}.json` to detect tampering, and any caller-supplied `folderOverride` is strictly constrained inside `ContentRootPath` to prevent path traversal. On Umbraco 19, uSync appears in its own top-level **Synchronisation** section (and `Umbraco.Community.Merchello.Deploy` `4.x` supports Umbraco Deploy 19).

### Option B: `Umbraco.Community.Merchello.Deploy`

```bash
dotnet add package Umbraco.Community.Merchello.Deploy
```

`MerchelloDeployComposer` registers the `umb://merchello-store-config/{guid}` UDI type with `UdiParser` and provides `IMerchelloDeployConnector` (`ListArtifactUdisAsync`, `GetArtifactAsync`, `ProcessDryRunAsync`, `ProcessAsync`, `ExportPackageJsonAsync`, `ImportPackageJsonAsync`) with deterministic SHA-256 artifact hashing.

## Related Guides

- [Automated Testing with Merchello.Testing](automated-testing.md)
- [Multi-Store Guide](../global-commerce/multi-store.md)
- [Go-Live Checklist](../getting-started/go-live-checklist.md)
