# Umbraco v17 / v18 / v19 Backoffice UI/UX Guide (Merchello)

Source of truth for native Umbraco v17/v18/v19 backoffice UI in `src/Merchello/Client/src/` (TypeScript, Lit, Vite, UUI).

## 1. Golden Rules
- Use Umbraco/UUI primitives first (`umb-workspace-editor`, `umb-body-layout`, `uui-box`, `umb-property-layout`, `uui-table`).
- Use `umb-property` / `umb-property-type-based-property` inside `umb-property-dataset` for action-enabled business fields (mandatory for product editor fields).
- Build workspace routes via `UmbPathPattern` or `@shared/utils/navigation.js` — never hardcode `/section/.../workspace/...`.
- Use Umbraco localization keys across all manifests (`#section_key` / `{#section_key}` in UFM descriptions) and components (`localizeTerm(this, "section_key", "UK fallback", ...args)` from `@localization/utils/localize.js`; `localizeStatusLabel` on status badges; locale-aware formatting via `getActiveBackofficeLocale()`; RTL direction via `getActiveBackofficeDirection()` / logical CSS properties `margin-inline-*`, `padding-inline-*`, `border-inline-*`, `text-align: start/end`). Never import `@umbraco-cms/backoffice/localization-api` directly in components/utilities (only `entrypoints/entrypoint.ts` connects `umbLocalizationManager` via `setLocalizationManager`). Follows Umbraco v17's exact 28-language roster (`ar`, `bs`, `cs`, `cy`, `da`, `de`, `en` [UK canonical fallback], `en-US` [US delta], `es`, `fr`, `he`, `hr`, `it`, `ja`, `ko`, `nb`, `nl`, `pl`, `pt`, `pt-BR`, `ro`, `ru`, `sv`, `tr`, `uk`, `vi`, `zh`, `zh-TW`), stored as JSON sources under `src/localization/dictionaries/<lang>/*.json` with 100% Vitest key + placeholder parity (`src/localization/localization.test.ts`). Modal footers: neutral Cancel/Close first, primary confirm right-most (`look="primary"` + semantic color).

## 2. Layout, Forms & UUI Accessibility

- **`umb-workspace-editor`:** Entity editing shell (header, action menu, tabs, footer, workspace-view routes from `meta.pathname` + `''` + `**`). Use `.enforceNoFooter=${true}` (Lit property binding, **never** bare HTML attribute `enforceNoFooter`).
- **`umb-body-layout`:** Section views, collections, complex modals (`main-no-padding`, `header-transparent`, `header-fit-height`, `header-no-padding`).
- **Sidebar modal footer pinning (`shared/styles/modal-layout.styles.ts`):** Every sidebar modal MUST include `modalLayoutStyles` (`:host { display: block; height: 100%; }`) so `slot="actions"` pins to drawer bottom.
- **`uui-box` & `umb-property-layout`:** Stack `uui-box` with `margin-top: var(--uui-size-layout-1)`. Use `umb-property-layout` for workspace rows (`slot="editor"`, `orientation="vertical"` when stacked); use `uui-form-layout-item` inside `slot="editor"` only for nested grouped controls.
- **Modal forms:** `umb-body-layout` → `uui-box` → `uui-form` → `<form id="..." @submit=...>` → `uui-form-layout-item`; validate with `form.checkValidity()`; put actions in `slot="actions"` (`form="..." type="submit"`), submit/reject via `UmbModalBaseElement`, focus primary control (`umbFocus()`).
- **UUI `label` contract (CRITICAL):** Always set `label` on `uui-select`, icon-only `uui-button`, `uui-toggle`, `uui-checkbox`, `uui-textarea`. Hidden-label toggles: `<uui-toggle label=${term}><uui-visually-hidden>${term}</uui-visually-hidden></uui-toggle>`. Dense table row checkboxes/radios: use `aria-label` (with row identity, never visible `label`), support `indeterminate` on select-all, and stop click propagation inside clickable rows.
- **Save only what the user edited (CRITICAL):** Never send every loaded value back on save: a page stays open while orders ship, schedules run and colleagues edit. Compare the form with the loaded DTO and send the changed fields (`products/utils/product-save-requests.ts`); send an edited stock figure with `expectedStock`; send the toggled list items, not the whole list (`products/utils/shipping-exclusions.ts`); in batch modals track the edited cells. After a failed save, take over only the live figures of the returned `stockConflicts`, matched by variant and warehouse ID (`acceptLiveStock`), and keep the edits. Never read values from an error message: names are not unique and wording changes.
- **Clear a field with an empty text:** the server ignores a field that is not sent (`undefined`/`null`), so `value || undefined` makes a field impossible to clear. Send `""` for a cleared text (`suppliers/utils/supplier-changes.ts`, `filters/utils/filter-changes.ts`).
- **Say when a load failed:** an empty list looks as if there is nothing to choose. When the edited record itself did not load, show `<merchello-load-error>` and disable Save. When only choices did not load (countries, tags, languages), report each load to `MerchelloMissingChoicesController` (`shared/controllers/`) and render it: the form can still be saved.

## 3. Modals, Buttons & Icons

- **Shell:** `uui-dialog-layout` for compact confirms; `umb-body-layout` for multi-field forms/pickers/toolbars.
- **Button semantics:** Close = default; Cancel = default/`secondary`; Save/Create = `look="primary" color="positive"`; Destructive = `look="primary" color="danger"`; Cautionary (`UmbConfirmModalData`) = `color="warning"` (rare); Tertiary = `secondary`/`outline`/`placeholder`.
- **Copy & icons:** Short action headline, consequence description (avoid "Are you sure..."), exact verb button, never icon-only primary/destructive actions. `umb-icon` for entity/extension icons, `uui-icon` for UI glyphs (`slot="icon"` inside `uui-menu-item`).

## 4. Property Actions & Entity Pickers

- **Product fields & Umbraco 19 property editor splits:** Host inside `<umb-property-dataset .value=${...} @change=${...}>`, render `<umb-property alias="..." label="..." property-editor-ui-alias="..." .config=${[]}>`, keep `alias` identical across DTO, dataset, and `propertyAction` manifests (`forPropertyEditorUis`). On `v19/main`, single-select editors use dedicated aliases (`Umb.PropertyEditorUi.Dropdown.Single`, `Umb.PropertyEditorUi.MediaPicker.Single`), numeric/picker bounds use `validationRange: { min, max }` / `validationLimit: { min, max }`, condition classes must assign `this.permitted = Boolean(...)` explicitly, and custom property editors MUST react to `value` changes in place (Umbraco 19 reuses editor instances across culture/variant switches instead of recreating them).
- **Entity inputs & zero-GUID rule (CRITICAL):** Never ask merchants or editors to find and paste raw GUIDs anywhere in the Backoffice UI. Prefer `umb-input-{document,media,document-type,media-type,language}`, `umb-user-group-input`, `MERCHELLO_PRODUCT_PICKER_MODAL`, or populated `<uui-select>` dropdowns over text inputs.

## 5. Tokens & Status Badge Contrast (CRITICAL)

- **6px UUI Grid:** `--uui-size-layout-1`/`2`, `--uui-size-space-1`..`6`, `--uui-color-{border,divider,surface,text-alt}`; token-driven typography (`uui-font`, `uui-text`, `uui-lead`).
- **Compact Warning & Pickup Badge Contrast:** `--merchello-color-warning-status-background: #8a6500` (`entrypoints/entrypoint.ts` + `shared/styles/badge.styles.ts`). Compact warning chips (`unfulfilled`, `partial`, `awaiting`, `warning`) MUST use `var(--merchello-color-warning-status-background, #8a6500)` + `#fff` text; never `var(--uui-color-warning-contrast)` on compact chips. Shared `badge.styles.ts` also defines `.ready-for-pickup` and `.picked-up` semantic chips for Click & Collect shipments.
- **Umbraco 17.8+ Token Traps:**
  - `--uui-color-current` is pale pink (`#f5c1bc`) in 17.8+. Never use it for info banners, icons, accents, or prices — use `--uui-color-interactive` or `--uui-color-selected`.
  - No `--uui-color-*-rgb` variables exist; use `color-mix(in srgb, var(--uui-color-positive) 10%, transparent)`.

## 6. Tables, Collections & Sorter

- **Standard Table (`<uui-table>`):** Use `<uui-table>` (not `<umb-table>` or raw `<table>`) wrapped in `.table-container` with `merchelloTableStyles` (`@shared/styles/table.styles.js`) to eliminate UUI double borders, avoid `overflow: clip` squashing, style crisp `white-space: nowrap` headers, right-align `.numeric-col` (`font-variant-numeric: tabular-nums`), and align `.actions-col` / `.actions-cell`. On master-detail split pages (Subscriptions, Gift Cards, Draft Orders), keep `.layout` single-column full-width until an item is selected (`.layout.has-detail`). Use sortable button headers (`aria-sort`), keyboard activation (`tabindex="0"`, `Enter`/`Space`, `:focus-visible`), and `_isAnchorClick`/`_isInteractiveElement` click guards.
- **Collection toolbar (`shared/styles/collection-layout.styles.ts`):** Always keep `.search-box` (`flex: 1 1 auto`) and `.header-actions` (`margin-left: auto; flex-shrink: 0`) inside `.filters > .filters-top` (even when search is conditional).
- **`UmbSorterController` & Draggable Settings Lists:** Use `UmbSorterController` with grab handles, position badges, keyboard **Move up / Move down** buttons, inline `<uui-toggle>` for Active, and sidebar modals for create/edit (never manual numeric `SortOrder` inputs) on ordered configuration lists (`return-reasons-tab`, `custom-order-statuses-tab`). Keep `containerSelector` mounted while enabled; disable in non-sortable/`readonly` modes and reset on return. Simple Mode Shipping mounts `<merchello-local-pickup-editor>` for Click & Collect.

## 7. Grouped RBAC Sidebar, Multi-Store Switcher & Trees

- **Grouped Sidebar (`src/section/manifest.ts`):** 4 native `sectionSidebarApp` (`kind: "menu"`) groups (**Sales**, **Catalog & Marketing**, **Logistics** [reactive `Merchello.Condition.StoreMode`], **Configuration**) with 16 top-level items and 6 native Umbraco expandable `kind: "tree"` subtrees:
  - **Primary-list trees** (clicking parent opens the main working view immediately; expanding reveals child workspaces):
    - **Orders** (`Merchello.Orders.Tree`) → `Draft Orders`, `Returns`, `Outstanding`, `Abandoned Checkouts`, `Subscriptions`.
    - **Analytics** (`Merchello.Analytics.Tree`) → Overview on root + 6 specialist report workspaces (`Tax liability`, `Products & SKUs`, `Sales breakdown`, `Payments & FX`, `Inventory`, `Customers & cohorts`) sharing persistent filter state via `analytics-filter.store.ts` (zero 7-tab overflow).
    - **Products** (`Merchello.Products.Tree`) → `Inventory`, `Collections`, `Product Types`, `Filters`, `Product Feeds`.
  - **Overview-hub trees** (clicking parent opens a clickable live-status card hub; expanding reveals child workspaces):
    - **Store Settings** (`Merchello.StoreSettings.Tree`) → 6 areas with at most 2 native `workspaceView` tabs each + native `menuBreadcrumb` footer on form-saved areas.
    - **Providers** (`Merchello.Providers.Tree`) → 7–8 category workspaces with `back-path` (reactive Enterprise-mode visibility for `Fulfilment`).
    - **Developer** (`Merchello.Developer.Tree`) → `Webhooks`, `API Keys`, `Config Sync`, `Audit Trail`, `Notification Handlers`.
- **Header Back Button Slot Rule (CRITICAL):** Never pass both `headline` and `back-path` on `<umb-workspace-editor>` (`umb-body-layout` renders `headline` before `#header-slot`, placing `←` to the right). Whenever `back-path` is set, omit `headline` and render `<h3 slot="header" class="workspace-header-headline">${headline}</h3>` so `←` renders cleanly to the left.
- **Zero-Empty-Group RBAC Invariant:** Every group's `Merchello.Condition.Permission` `match`/`matchAny` MUST equal the **exact union** of its child `menuItem` verbs (`src/section/manifest.test.ts`).
- **Multi-Store Switcher & Configuration Order:** Under **Configuration**, `Stores` (`500`) sits above `Store Settings` (`400`, always editing the active store with headline/save-button store naming and an `All Stores` store-picker guard). The sidebar **Active Store** switcher stays hidden in single-store mode; when multiple stores exist, store switching dispatches `merchello:before-store-change` (interceptable by `MerchelloSaveShortcutController` when dirty), emits `merchello:store-changed`, propagates `X-Merchello-Store` on API requests, and reconnects SignalR hubs with `?storeId=`.
- **Trees:** Manage state in tree context managers, preserve `ancestors`, auto-expand owning sidebar trees via `MerchelloTreeExpansionController`, and reload via `UmbRequestReload{ChildrenOf,StructureFor}EntityEvent`.

## 8. Routing, Manifests & Workspace Edge Cases

- **Manifest casing trap (CRITICAL):** `workspaceView`, `sectionView`, `dashboard` use `meta.pathname`; `collectionView` uses `meta.pathName` (capital `N`).
- **Router slot (`umb-router-slot`):** Order explicit routes → default clone `path: ''` → catch-all `path: '**'` last.
- **Save shortcut & dirty guard (`shared/controllers/save-shortcut.controller.ts`):** Attach `MerchelloSaveShortcutController` for `Ctrl/Cmd+S`, `beforeunload`, `willchangestate` (`UMB_DISCARD_CHANGES_MODAL`), and `merchello:before-store-change` without blocking intra-workspace tab switches.
- **Query-param deep-link modals (CRITICAL):** For `?mcpAuthorize=`, `?mcpProposal=`, `?mcpHandoff=`, **never** call `window.history.replaceState(...)` right before `modalManager.open(...)` (Umbraco 17's `router-slot` dismisses the modal on `changestate`). Deduplicate with a module-level `Set<string>`, await `this.updateComplete` + ~150ms settle wait, and defer `replaceState` cleanup to `finally`.
- **Split-view:** Variant paths use `_&_` delimiter + variant-scoped dataset/validation contexts.

## 9. Ecosystem Integrations, Extension Manifests & Storefront Widgets

- **Auth & SignalR (Umbraco 19 Cookie Auth):** Default fetch `credentials: "include"` (`__Host-umbAccessToken` / Umbraco 19 backoffice auth cookie) and SignalR `withCredentials: true`. On `v19/main`, **never** call `authContext.getLatestToken()` / `token()` or pass SignalR `accessTokenFactory`; check `authContext.isAuthorized`, and forward API/401 activity to `UMB_AUTH_SIGNALER_CONTEXT` (`signalActivity()` / `requestTimeout()`) so Umbraco 19's idle timeout dialog does not interrupt active Merchello work. `MerchelloDataSyncHub` broadcasts strictly to authorized per-run groups (`SubscribeRun`/`UnsubscribeRun`, never `Clients.All`).
- **Reactive Workspace Identity:** Routable workspaces MUST expose RxJS `readonly unique: Observable<string | undefined>` (`id` / `"new"` / `undefined`) and sync `UmbEntityContext.setUnique(...)` for Umbraco & `Umbraco.AI`. `MerchelloProductsWorkspaceContext` exposes `IS_CONTENT_WORKSPACE_CONTEXT = true` + `structure`/`propertyStructureById`.
- **Zero-Coupling Companion Manifests:**
  - `src/ai/`: `type: "uaiEntityAdapter"` manifests using local type mirrors (never depend on `@umbraco-ai/*`); `src/localization/` supplies `uaiToolScope_{scopeId}{Label,Description}`.
  - `src/automate/`: 5 passive `propertyEditorUi` pickers (`StorePicker`, `WarehousePicker`, `CustomerSegmentPicker`, `ProductFeedPicker`, `ServerSideActionPicker`) with zero dependency on Umbraco Automate.
- **Backoffice UI Extension Manifests (`src/extensions/`):** 4 official Umbraco extension types (`merchelloOrderDetailSection`, `merchelloProductDetailSection`, `merchelloCustomerDetailSection`, `merchelloDashboardCard`) let agencies inject custom Lit components into detail workspaces and dashboards.
- **Storefront Drop-In Widgets (`src/storefront-widgets/`):** Built via `npm run build:widgets` (`scripts/build-storefront-widgets.mjs`) into unhashed `/App_Plugins/Merchello/js/storefront/{account-portal,mini-cart}.js` (`<merchello-account-portal>`, `<merchello-mini-cart>`).

## 10. Backoffice Security & Secret Hygiene

- **RBAC UI Gates (`MerchelloPermissionsController` & Boot Bundle Hygiene):** Reactive Lit controller gating controls against `MERCHELLO_PERMISSIONS.*` (complements, never replaces, backend policies). `Merchello.Condition.Permission` uses a lazy `api: () => import("@permissions/conditions/permission.condition.js")` manifest entry so `bundle.manifests-*.js` stays lean (~116 KB) without eagerly pulling `merchello-api.ts` into the Umbraco boot chunk.
- **Sanitization (`shared/utils/sanitize-svg.ts`):** Always sanitize provider `iconSvg`/`iconHtml` through `sanitizeSvg`/`sanitizeIconHtml` (DOMPurify, forbidding `<style>` alongside scripts/event handlers) before `unsafeHTML(...)`, and validate external provider URLs through `getSafeHttpUrl` (e.g. `test-provider-modal.element.ts`). Route client blob downloads through `triggerBlobDownload` (deferred `URL.revokeObjectURL`) and neutralize leading whitespace + newlines before CSV formula characters (`[=+\-@]`) via `shared/utils/csv.ts`.
- **Masked Secrets & Store-Override Parity (`shared/utils/provider-secret.ts`):** Use `MASKED_PROVIDER_SECRET` (`"********"`), `isMaskedSecretPlaceholder`, and `getUpdatedSecretValue` so saving non-secret fields never overwrites stored credentials. All 6 provider modals check `isStoreOverride`/`inheritsGlobal` and require explicit re-entry of required sensitive credentials when creating a first Store Override from inherited Global Defaults (enforced server-side across Payment, Shipping, Tax, Fulfilment, ExchangeRate, and Review provider controllers).
- **Store-Switch Dirty & State Hygiene:** `MerchelloSaveShortcutController` deduplicates synchronous `willchangestate` events and intercepts `merchello:before-store-change`; `MerchelloHealthChecksDashboardElement` subscribes to `MERCHELLO_STORE_CHANGED_EVENT` and invalidates in-flight run tokens on store switch.
- **Untrusted HTML Previews:** Render email previews inside `<iframe sandbox="" .srcdoc=${...}>` (never `allow-same-origin` or `allow-scripts`).
