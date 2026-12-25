---
title: Environment Config Sync, uSync & Umbraco Deploy
description: Synchronize deterministic, zero-PII, zero-secret Merchello store configuration across Dev, Staging, and Production using built-in JSON Config Sync, uSync, or Umbraco Deploy.
---

# Environment Config Sync, uSync & Umbraco Deploy

Promoting store settings, tax groups, regional markets, custom order statuses, return reasons, document templates, and email configurations from Dev → Staging → Production shouldn't require manual clicking in every environment—and must **never** leak customer PII or encrypted payment API keys into Git.

Merchello provides **three tightly integrated DevOps layers** built on a single deterministic, zero-PII, zero-secret engine (`IStoreConfigSyncService`):

1. **Built-In Backoffice JSON Config Sync** (`Merchello → Configuration → Developer → Config Sync` + REST API)
2. **`Umbraco.Community.Merchello.uSync`** (Git folder sync under `uSync/v17/Merchello/*`, `uSync/v18/Merchello/*`, or `uSync/v19/Merchello/*` per Umbraco major line)
3. **`Umbraco.Community.Merchello.Deploy`** (Umbraco Cloud / Deploy `umb://merchello-store-config/{guid}` UDI artifacts)

## Dev → Staging → Prod Sync Pipeline

```mermaid
flowchart LR
    Dev["Dev Environment\nStore Settings, Markets, Tax Groups,\nStatuses, Returns, Reviews, Docs & Emails"] --> Engine["IStoreConfigSyncService\nZero-PII & Zero-Secret Snapshot\n(Provider SettingsJson NEVER exported)"]
    Engine --> JSON["Developer -> Config Sync\nExport / Dry-Run Diff Table / Apply"]
    Engine --> USync["Umbraco.Community.Merchello.uSync\nuSync/v{17,18,19}/Merchello/{storeKey}.json + .config"]
    Engine --> Deploy["Umbraco.Community.Merchello.Deploy\numb://merchello-store-config/{guid}\nSHA-256 Artifact Hash"]
    JSON --> Prod["Staging / Production\nIdempotent GUID/Alias Upsert\n+ Cache Invalidation"]
    USync --> Prod
    Deploy --> Prod
```

## Security Guarantees & Import Guards (Always Enforced)

| Included in Config Snapshots | Strictly Excluded (Never Exported) |
| --- | --- |
| Store calculation, display & operational settings (currency, gross/net tax, rounding, invoice prefix/template, `HeadlessCatalogRequireApiKey`, checkout, policies, abandoned checkout, invoice reminders, `Reviews`, `Returns`, `BackInStock`, email branding) | Customer records, addresses, emails, or any PII |
| Tax Groups & Regional Tax Rates | Orders, Invoices, Baskets, Payments, Returns, Reviews, Draft Orders, Gift Cards, Subscriptions |
| Markets, their countries and their shipping tax setting | Encrypted `ProviderConfiguration.SettingsJson` (API keys, webhook secrets, passwords) |
| Custom Order Sub-Statuses & Return Reasons | OAuth grants, MCP API keys, Storefront API keys, or Download Token secrets |
| Document Templates & Email Templates, including the names of email attachments | |
| Non-secret Provider Metadata (`ProviderKey`, `DisplayName`, `IsEnabled`, `SortOrder`), for information only: an import does not use it | |

### Set these by hand on each site

A config file does not carry:

- Price lists, shipping options, warehouses, shipping tax overrides, discounts and provider settings
- The store's email address, phone number, postal address and website address, and the sender of its emails
- Which stores exist, their domains, and their users, products and warehouses
- The store name and logo that shoppers see
- Who gets access: MCP, and all UCP settings such as the allowed agents

A file has names and media keys, not the files behind them. Deploy your email templates (`.cshtml`), your attachment code and your media in the usual way. When an email template or attachment does not exist on the target site, the preview and the import show a warning. They do not check logos.

### What an import does

- **All or nothing.** When one part of the file has an error, nothing is saved. You see every error at once.
- **The preview tells the truth.** It runs the same code as the import and only leaves out saving, so it shows the same changes, warnings and errors.
- **Twice is the same as once.** A second import of the same file changes nothing.
- **Items are matched by ID, then by alias or name.** Emails are matched by topic and name.
- **Nothing outside the file is deleted.** Tax groups, markets, statuses, templates, emails and return reasons that are not in the file stay.
- **The lists inside an item are complete.** Regional tax rates of a tax group and countries of a market that are not in the file are removed. When the whole list (`Rates` or `CountryCodes`) is missing from the item, the target keeps its own list.
- **Older files work.** A setting that is not in the file stays as it is on the target, also a single setting of the checkout or of an email. A setting that is in the file as `null`, such as a description, is cleared.
- **A new tax rate needs its percentage.** An existing tax group or regional rate without `taxPercentage` in the file keeps the percentage it has. A new one is refused, and the message names it, because 0% is a real tax rate. In other new items, a missing number gets the same default as in the Backoffice, for example no price adjustment for a market.
- **"Not set" does not overwrite.** When the source has no currency or default shipping country, the target keeps its own.
- **The rules of the Backoffice apply.** For example, a store with several warehouses cannot switch to Simple Mode. Only the settings that change are checked, so a site can always import its own export, and an old value that is not valid today does not block another setting. A site that has no store settings yet already runs in Simple Mode, so an import that creates them in Simple Mode is accepted. When the site has several warehouses, a warning then says how to switch to Advanced Mode.
- **Warnings do not stop an import.** The preview and the result show them, and an import also writes them to the Umbraco log.
- **Your code hears about it.** Changed tax groups publish `TaxGroupCreatedNotification` or `TaxGroupSavedNotification` after the import. The notifications that can cancel a save (`TaxGroupCreatingNotification`, `TaxGroupSavingNotification`) are not published, because a preview could not show that your code would refuse.

A store has at most one default market, also after an import. When the file marks one, that one becomes the default, also when the file does not say that the old one is no longer the default. When the file or the store has several, one is kept and a warning names it: the one that checkout uses now, when that is possible, so that prices do not change. When the default market is not active, a warning says that checkout then has no default market.

Document templates have one default per kind, by the same rule: the one that the file marks wins, and a warning names the one that is kept when there are several.

### Permissions

An import in the Backoffice or through the REST API needs the same permissions as making the change by hand:

| The file changes | You need |
| --- | --- |
| Anything | `Merchello.Settings.Write` |
| Markets | `Merchello.Catalog.Write` as well |
| Tax groups | Access to all stores as well |
| The custom checkout script | To be an Umbraco Administrator |

`Merchello.Catalog.Write` is needed only when a market really changes. The preview needs `Merchello.Settings.Read` and shows a warning for each permission that you lack.

An export needs `Merchello.Settings.Read`. Markets are in it only when you also have `Merchello.Catalog.Read`. Without it, the file says `"leftOut": ["markets"]`, and the preview and the import of that file show a warning. A preview then also says that a market changes, but not how.

!!! note "uSync and Umbraco Deploy do not check Merchello permissions"
    They often run without a user: at start-up, from the command line or in a deployment. Everyone who can start a uSync import or a deployment, or who can change the files, can therefore change all Merchello settings in them, including tax groups and the checkout script. Give access to uSync, Deploy, your repository and your server only to people who may do that.

### Audit trail

Every import writes one entry to the [audit trail](../store-configuration/audit-trail.md): who, from where (Backoffice, API key, `uSync` or `Deploy`), which store, what changed, and whether it succeeded. Failed imports are there too, with the reason. Previews are not. Requests that are refused before the import starts are not either, such as a file that fails the integrity check.

### Multi-Store & PCI Import Safeguards

- **PCI `Checkout.CustomScriptUrl` guard:** Because `Checkout.CustomScriptUrl` injects executable JavaScript onto PCI checkout pages, changing its value during a non-dry-run import requires an authenticated **human Umbraco Administrator** (`ConfigSyncApiController.ImportConfig` rejects non-admin `Merchello.Settings.Write` users and **all M2M API keys** with **`403 Forbidden`**). Additionally, `StoreConfigSyncService` validates that `CustomScriptUrl` is either a **same-origin relative path starting with `'/'`** or an **HTTPS URL on a configured store domain**.
- **Multi-store `TaxGroups` global authorization:** Because `TaxGroups` are shared across stores, importing a snapshot with `IncludeTaxGroups = true` and one or more `TaxGroups` enforces global resource authorization (`GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync` — requires an Umbraco Administrator or access to all active stores; otherwise `403 Forbidden`).
- **`All Stores` scope rejection (`409 Conflict`):** Non-dry-run imports (`POST /umbraco/api/v1/config-sync/import`) fail closed with **`409 Conflict`** whenever the Backoffice **All Stores** scope is active — switch to a specific store before importing.

## Merchant Setup (Backoffice First)

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-config-sync/edit/config-sync</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Environment Config Sync under Developer Subtree](../assets/screenshots/backoffice-config-sync.png){ loading=lazy }

<figcaption><strong>Zero-Secret Config Sync:</strong> Export deterministic JSON snapshots, paste or load a file on Staging/Production, inspect the dry-run diff table, and apply idempotently.</figcaption>
</figure>

1. Open **Merchello → Configuration → Developer → Config Sync** (select a specific store in multi-store setups).
2. Click **Export Snapshot to Editor** or **Download `.json`** to capture the active store's deterministic snapshot.
3. On the target environment, paste the JSON or click **Load `.json` File**, then click **Preview Dry-Run Diff**.
4. Review every `Create`, `Update`, and `Unchanged` row in the diff table before clicking **Apply Import** (see [Permissions](#permissions)).

## Agency DevOps Setup (`uSync` & `Umbraco Deploy`)

### Option A: `Umbraco.Community.Merchello.uSync`

```bash
dotnet add package Umbraco.Community.Merchello.uSync
```

`MerchelloUSyncComposer` automatically registers `IMerchelloUSyncService` and hooks uSync's export, report and import. Whenever you run a uSync export or import, Merchello writes/reads deterministic `{storeKey}.json` + `{storeKey}.config` XML manifests under the matching default folder (`uSync/v17/Merchello/` on `2.x`, `uSync/v18/Merchello/` on `3.x`, and `uSync/v19/Merchello/` on `4.x`; override via `Merchello:uSync:FolderPath`). An import checks `{storeKey}.json` against the SHA-256 hash in `{storeKey}.config` (see [Integrity check](#integrity-check)), and any caller-supplied `folderOverride` is strictly constrained inside `ContentRootPath` to prevent path traversal. On Umbraco 19, uSync appears in its own top-level **Synchronisation** section (and `Umbraco.Community.Merchello.Deploy` `4.x` supports Umbraco Deploy 19).

**See what happened.** Every store file gets its own row under **Merchello store configuration** in uSync's result list, for **Report** and for **Import**. A file that is refused shows **ImportFail**, with the file name, the reason and what to do. The other files are still imported. Warnings of an import, such as a missing email template, are in the row and in the Umbraco log.

**Import by hand.** The **Import** button in **Settings → uSync** and the uSync command line always import Merchello's files.

**Import at start-up.** Merchello's files never overwrite store settings at start-up by themselves:

| uSync setting | What Merchello does |
| --- | --- |
| [`ImportAtStartup`](https://docs.jumoo.co.uk/usync/uSync/reference/config/) | Imports nothing, unless `Merchello:uSync:ImportAtStartup` is `true` |
| [`ImportOnFirstBoot`](https://docs.jumoo.co.uk/usync/uSync/reference/config/) | Imports the files only when Merchello has not been set up or used on this site |

"First boot" is the first start with uSync, not with an empty database. It also happens when you add uSync to an existing shop. Merchello counts as set up when the site has a store, tax group, market, custom status, document or email template, changed return reason, warehouse, product or invoice.

When Merchello's files were left out and differ from the database, a warning in the Umbraco log and the [health check](../health-checks/health-checks.md) **uSync Store Configuration Files** say so. Nothing is wrong then: import by hand, or turn on the setting below.

To import the files at every start, turn on both settings:

```json
{
  "uSync": {
    "Settings": {
      "ImportAtStartup": "All"
    }
  },
  "Merchello": {
    "uSync": {
      "ImportAtStartup": true
    }
  }
}
```

!!! warning "The files then overwrite Backoffice changes"
    With both settings on, the files win at every start: a setting that someone changed in the Backoffice goes back to the value in the file.

Merchello imports just after start-up, when its database tables exist. If its migration failed, it handles the files after a later attempt that succeeds (it tries for an hour). Nobody sees uSync's result list then, so files that are refused appear in the Umbraco log and in the health check.

!!! note "Several stores on an empty site"
    An import does not create stores, except the first store of an empty site. With several store files, that is the file whose name comes first in the alphabet: `de.json` before `uk.json`. **That store becomes the default store.** The other files are refused, because their stores do not exist yet.

    To choose the default store yourself, put only the `.json` and `.config` file of that store in the folder for the first import. Then create the other stores with the same store keys, add their files and import again. An administrator can also promote another store to default later.

### Option B: `Umbraco.Community.Merchello.Deploy`

```bash
dotnet add package Umbraco.Community.Merchello.Deploy
```

`MerchelloDeployComposer` registers the `umb://merchello-store-config/{guid}` UDI type with `UdiParser` and provides `IMerchelloDeployConnector` (`ListArtifactUdisAsync`, `GetArtifactAsync`, `ProcessDryRunAsync`, `ProcessAsync`, `ExportPackageJsonAsync`, `ImportPackageJsonAsync`) with deterministic SHA-256 artifact hashing. The same configuration gives the same hash on every server.

`ImportPackageJsonAsync` processes every artifact of the package. When one or more fail, it throws `MerchelloDeployImportException` at the end: `Errors` has one message per failed artifact, and `Results` has the artifacts that succeeded. Read `Warnings` of each result; the Umbraco log has them too. Let your deployment step fail on this exception.

## Integrity check

Both packages refuse a file that was changed or damaged after the export. The hash protects against mistakes, such as a bad merge or a hand edit. It is not a signature: use your Git and server permissions to control who can change files.

The hash covers what the configuration says, not how the file is written. These do **not** matter:

- Line endings, so Git's `core.autocrlf` and a mix of Windows, Linux and macOS are fine
- A byte order mark, indentation, and the order of properties
- The time of the export
- Settings that a newer or older version of Merchello has and this one does not

A different value does matter, and so does a property that is in the file twice. When a file is refused, export it again on the source site and copy **both** files.

### Different Merchello versions

!!! warning "Umbraco Deploy: update the target site before the source site"
    Merchello 2.14.2 and older cannot check a package of a newer version, so they refuse it. Update Production first, then Staging, then Dev. If you update the source first, transfers fail until the target is updated.

| Exported by | Imported by | uSync files | Deploy packages |
| --- | --- | --- | --- |
| 2.14.2 or older | Newer | Works, also when the line endings were changed | Works, also between Windows and Linux |
| Newer | 2.14.2 or older | Works while the line endings stay as exported (LF) | **Refused**, with an error |
| Newer | Newer | Works | Works |

If a target site still runs 2.14.2 or older, stop Git from changing the line endings. Add this to `.gitattributes`:

```text
**/uSync/**/Merchello/** -text
```

## Related Guides

- [Automated Testing with Merchello.Testing](automated-testing.md)
- [Multi-Store Guide](../global-commerce/multi-store.md)
- [Go-Live Checklist](../getting-started/go-live-checklist.md)
