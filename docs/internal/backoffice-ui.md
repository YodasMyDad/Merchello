# Umbraco v17 Backoffice UI/UX Guide (Merchello)

Source of truth for building native-feeling Umbraco v17 backoffice UI in `src/Merchello/Client/src/` (TypeScript, Lit, Vite, UUI). Distilled from an audit of Umbraco CMS v17 client source and `@umbraco-ui`.

## 1. Golden Rules
- Use Umbraco primitives first: `umb-workspace-editor`, `umb-body-layout`, `uui-box`, `umb-property-layout`, `uui-table`. Do not build custom layout wrappers or raw HTML `<table>` elements when UUI/Umbraco primitives exist.
- Use `umb-property` / `umb-property-type-based-property` inside `umb-property-dataset` for action-enabled business fields (mandatory for product editor fields); do not default to raw `uui-input`.
- Construct workspace routes with `UmbPathPattern` constants or `@shared/utils/navigation.js` helpers, never hardcode `/section/.../workspace/...` strings inline.
- Use Umbraco localization keys (`#general_close`, `#general_cancel`, `#buttons_save`, `#general_delete`; `this.localize.term(...)`).
- Modal action bars: neutral Cancel/Close first, primary confirm action right-most (`look="primary"` + semantic color).

## 2. Layout & Forms

- **`umb-workspace-editor`:** Entity editing shell (wraps `umb-body-layout`; handles header, action menu, tabs, footer slots; generates workspace-view routes from `workspaceView` manifests `meta.pathname` + default `''` and catch-all `**`). Use `headline`, `back-path`, and `.enforceNoFooter=${true}` (Lit property binding, **never** bare HTML attribute `enforceNoFooter`, which Umbraco ignores on list/read-only workspaces).
- **`umb-body-layout`:** Section views, collection pages, complex modals. Main area scrolls (`overflow-y: auto`) with default padding. Attributes: `main-no-padding`, `header-transparent`, `header-fit-height`, `header-no-padding`.
- **Sidebar modal footer pinning (`shared/styles/modal-layout.styles.ts`):** Every sidebar modal MUST include `modalLayoutStyles` (which enforces `:host { display: block; height: 100%; }`) so `umb-body-layout`'s `slot="actions"` footer pins to the bottom of the drawer instead of floating mid-viewport.
- **`uui-box`:** Major content sections. Stack with `margin-top: var(--uui-size-layout-1)`.
- **Workspace field rows (`umb-property-layout`):** Horizontal label + `slot="editor"` (auto-stacks on narrow widths; `orientation="vertical"` forces stacked; supports `mandatory`, `invalid`, UFM description). Use `uui-form-layout-item` inside `slot="editor"` only for nested grouped controls.
- **Modal forms:** `umb-body-layout` → `uui-box` → `uui-form` → `<form id="..." @submit=...>` → `uui-form-layout-item` (`uui-label slot="label" for="..." required` + full-width input). Validate with `form.checkValidity()`. Put action buttons in `slot="actions"` with `form="..." type="submit"` on primary button; call `_submitModal()` / `_rejectModal()` via `UmbModalBaseElement`; give initial focus to primary control (e.g. `umbFocus()`).

### UUI Control Label & Accessibility Contract (CRITICAL)
Controls (`uui-button`, `uui-select`, `uui-toggle`, `uui-checkbox`, `uui-textarea`) warn in dev mode when `label` is missing. Never rely on surrounding `umb-property-layout` or placeholder text alone:
- Always set `label` on `uui-select` (maps to accessible name, not rendered visibly) and icon-only `uui-button`.
- For hidden-label toggles: `<uui-toggle label=${term}><uui-visually-hidden>${term}</uui-visually-hidden></uui-toggle>`.
- **Dense tables/lists:** Do **not** put visible `label="Select ..."` on row `uui-checkbox`/`uui-radio` (breaks layout). Use `aria-label` including row identity (`name || id`), support `indeterminate` on header select-all, and stop click propagation inside clickable rows.

## 3. Modals, Buttons & Icons

- **Shell choice:** `uui-dialog-layout` for compact confirms/choices; `umb-body-layout` for multi-field forms, pickers, or toolbar flows.
- **Button semantics:**

| Intent | Pattern |
| --- | --- |
| Close / dismiss | default look, no color |
| Cancel (non-destructive) | default or `look="secondary"` |
| Save / create / submit | `look="primary" color="positive"` |
| Destructive confirm | `look="primary" color="danger"` |
| Cautionary confirm (`UmbConfirmModalData`) | `color="warning"` (rare) |
| Tertiary inline | `look="secondary"` / `"outline"` / `"placeholder"` |

- **Dialog copy (UUI style guide):** Short action headline; description explains consequence without repeating headline; avoid "Are you sure..."; action button uses exact verb (`Delete`, `Publish`); never ship icon-only primary/destructive actions.
- **Icons:** `umb-icon` for backoffice entity/extension icons; `uui-icon` for generic UI glyphs; `slot="icon"` inside `uui-menu-item`.

## 4. Property Actions (Mandatory for Product Fields)

`umb-property` renders `umb-property-action-menu` by matching `property-editor-ui-alias` against `type: 'propertyAction'` manifests' `forPropertyEditorUis`, reading/writing via `UMB_PROPERTY_DATASET_CONTEXT`:
1. Host fields inside `<umb-property-dataset .value=${...} @change=${...}>`.
2. Render each action-enabled field via `<umb-property alias="..." label="..." property-editor-ui-alias="..." .config=${[]}>` (or `umb-property-type-based-property`).
3. Keep `alias` identical across DTO, dataset, and action manifests. Never replace action-enabled product fields with raw `uui-input`/`uui-select` or omit dataset context.

## 5. Component Playbook & Status Badge Contrast

- **Entity inputs:** Prefer `umb-input-document`, `umb-input-media`, `umb-input-document-type`, `umb-input-media-type`, `umb-input-language`, `umb-user-group-input` over custom pickers.
- **Status & loading:** `uui-badge`, `uui-tag`, `uui-loader`, `uui-loader-bar`, `uui-loader-circle`.
- **Compact Status Badge Contrast (CRITICAL):** `--merchello-color-warning-status-background: #8a6500` is registered centrally in `entrypoints/entrypoint.ts` and `shared/styles/badge.styles.ts`. Warning-like compact badges/chips (`unfulfilled`, `partial`, `awaiting`, `warning`) in tables, headers, and cards MUST use background `var(--merchello-color-warning-status-background, #8a6500)` with text `#fff` consistently across list and detail views. Never use `var(--uui-color-warning-contrast)` on compact chips (can render dark low-contrast text). Larger warning callout panels may still use standard UUI warning tokens.
- **Umbraco 17.8+ Token Traps (CRITICAL):**
  - `--uui-color-current` resolves to pale pink (`#f5c1bc`) in Umbraco 17.8+. Never use `--uui-color-current` for info banners, icons, accents, or prices — use `--uui-color-interactive` or `--uui-color-selected` instead (`--uui-color-current-standalone` / `--uui-color-current-contrast` remain valid for high-contrast pills).
  - UUI does **not** ship `--uui-color-*-rgb` variables. Never write `rgba(var(--uui-color-positive-rgb), 0.1)`; use standard CSS `color-mix(in srgb, var(--uui-color-positive) 10%, transparent)`.

## 6. Tables, Collections & Sorter

- **Standard Table Primitive (`<uui-table>`):** Merchello standardizes on `<uui-table>` across primary commerce list/collection views (Orders, Products, Customers, Discounts, Upsells, Warehouses, Feeds, etc.) and admin modals rather than `<umb-table>` or raw HTML `<table>`. Pair `<uui-table>` with UUI tokens, `font-variant-numeric: tabular-nums` on prices/counts, sortable button headers with `aria-sort`, keyboard row activation (`tabindex="0"`, `Enter`/`Space`, `:focus-visible`), and interactive-element click guards (`_isAnchorClick` / `_isInteractiveElement`) so checkboxes, links, and popovers never trigger row navigation.
- **Collection toolbar layout (`src/Merchello/Client/src/shared/styles/collection-layout.styles.ts`):** Always keep `.search-box` (`flex: 1 1 auto`) and `.header-actions` (`margin-left: auto; flex-shrink: 0`) inside `.filters > .filters-top` on the same row (stacks vertically `< 768px`). Never place `.header-actions` as a standalone sibling above `.filters`. If search is conditional, still keep `.filters-top` around `.header-actions`.
- **`UmbSorterController` quirk:** Keep the `containerSelector` element mounted whenever sorter is enabled; disable sorter in non-sortable or `readonly` modes and re-enable/reset model on return.

## 7. Grouped RBAC Sidebar & Trees

- **Grouped Section Sidebar (`src/section/manifest.ts`):** Merchello organizes navigation into 4 native Umbraco `sectionSidebarApp` (`kind: "menu"`) groups with `type: "menuItem"` children: **Sales**, **Catalog & Marketing**, **Logistics** (reactive Simple vs Enterprise swap via `Merchello.Condition.StoreMode`), and **Configuration & Developer** (including explicit **Store Settings**).
- **Zero-Empty-Group RBAC Invariant:** Every grouped `sectionSidebarApp` MUST carry a `Merchello.Condition.Permission` condition whose `match` / `matchAny` verbs equal the **exact union** of its child `menuItem` permission verbs (enforced by `src/section/manifest.test.ts`), so restricted roles never see empty group headings.
- **Tree & Picker Contracts:** When using `umb-tree` / `umb-tree-picker-modal`, keep selection/expansion state in tree context managers, preserve `ancestors` for trailing-slash-safe active-chain highlighting, and reload via `UmbRequestReloadChildrenOfEntityEvent` / `UmbRequestReloadStructureForEntityEvent` (never hand-mutate tree DOM).

## 8. Routing, Manifests & Workspace Edge Cases

- **Manifest casing trap (CRITICAL):** `workspaceView`, `sectionView`, and `dashboard` use `meta.pathname`; `collectionView` uses `meta.pathName` (capital `N`). Never mix them.
- **Workspace manifests:** `type: 'workspace'`, `kind: 'routable'`, `meta.entityType`; `workspaceView` (`element: () => import(...)`, sorted by descending `weight`); `workspaceAction` (`label`, `look`, `color`, `href`, `additionalOptions`).
- **Router slot (`umb-router-slot`):** Handle `@init` (`absoluteRouterPath`) and `@change`. Always order routes: explicit routes → first-route clone at `path: ''` → catch-all `path: '**'` last. Don't mix slot fallback with routed views.
- **Save shortcut & unsaved changes guard (`shared/controllers/save-shortcut.controller.ts`):** Attach `new MerchelloSaveShortcutController(this, { onSave, canSave, isDirty, sameWorkspacePrefix })` in detail workspace constructors to provide `Ctrl/Cmd+S` saving, native `beforeunload` + `willchangestate` (`UMB_DISCARD_CHANGES_MODAL`) protection without blocking intra-workspace tab switches, and `merchello:before-store-change` dirty interception when switching active stores. Do not bypass with manual `history.pushState()`.
- **New-entity redirect:** `isNew -> false` redirects `create` to `edit/:id` with delayed timing in workspace controllers to avoid modal-route races.
- **Query-parameter deep-link modals (CRITICAL):** When auto-opening a modal from a URL query param (e.g. `?mcpAuthorize=`, `?mcpProposal=`, `?mcpHandoff=`), **never** call `window.history.replaceState(...)` immediately before `modalManager.open(...)` — Umbraco 17's `router-slot` handles `changestate` and auto-dismisses the modal mid-open. Instead, deduplicate with a module-level `Set<string>`, await `this.updateComplete` plus a ~150ms settle wait before opening, and defer `replaceState` query-param cleanup to `finally` after modal dismissal (see `overview-dashboard.element.ts`, `store-configuration-tabs.element.ts`, `providers-workspace-editor.element.ts`).
- **Split-view contract:** Variant paths use delimiter `_&_` and variant-scoped dataset/validation contexts. Do not duplicate this wiring in views.

## 9. Spacing & Visual Tokens (6px UUI Grid)

- Use UUI tokens only (no ad-hoc pixel systems): `--uui-size-layout-1`/`2`, `--uui-size-space-1`..`6` (most used: `layout-1`, `space-2`..`5`), `--uui-color-border`, `--uui-color-divider`, `--uui-color-surface`, `--uui-color-text-alt`.
- Typography: token-driven (`uui-font`, `uui-text`, `uui-lead`, `uui-css.css`); avoid custom admin font stacks.

## 10. Umbraco 17.8+ Workspace & Umbraco.AI Integration Contract

- **Auth & SignalR credentials:** Umbraco 17+ defaults to cookie-backed auth tokens (`__Host-umbAccessToken`). Default API credentials to `"include"` in `entrypoints/entrypoint.ts` and configure SignalR hubs with `withCredentials: true`. `MerchelloDataSyncHub` / `DataSyncSignalRProgressNotifier` publishes run progress strictly to authorized per-run groups (`SubscribeRun` / `UnsubscribeRun`, never `Clients.All`).
- **Reactive workspace identity:** Every routable entity workspace MUST expose a reactive RxJS `readonly unique: Observable<string | undefined>` (emitting `id` on edit, `"new"` on create, `undefined` on list views) and keep `UmbEntityContext.setUnique(...)` synchronized (`id` on edit, `null` on create, collection root unique on list views) so Umbraco and `Umbraco.AI`'s `UaiWorkspaceRegistryContext` track the active entity accurately.
- **Content workspace surface (Products):** `MerchelloProductsWorkspaceContext` exposes `IS_CONTENT_WORKSPACE_CONTEXT = true`, `structure` (`variesByCulture: of(false)`, `variesBySegment: of(false)`, `contentTypeAliases` observable, `getContentTypeProperties`, `getPropertyStructureByAlias`), and `propertyStructureById`, allowing built-in Umbraco property editors (TipTap, Block List) and `Umbraco.AI.Prompt` to attach natively without hard coupling.
- **Zero-coupling `uaiEntityAdapter` manifests (`src/ai/`):** Register `type: "uaiEntityAdapter"` manifests in `src/ai/manifest.ts` using local interface mirrors (`src/ai/types/uai-entity-adapter.types.ts`), never add `@umbraco-ai/*` to `package.json`. When `Umbraco.AI` is not installed, Umbraco's extension registry safely ignores the extension type.
- **Localization (`src/localization/`):** Provide `en` localization entries including `uaiToolScope_{scopeId}Label` and `uaiToolScope_{scopeId}Description` for every Merchello AI tool scope.

## 11. Backoffice Security, RBAC UI Gates & Secret Hygiene

- **Reactive RBAC UI Gates (`permissions/controllers/permissions.controller.ts`):** Use `MerchelloPermissionsController` (Lit `ReactiveController`, safe in mocked Vitest hosts) to hide/disable create, edit, delete, export, and provider-management controls based on `MERCHELLO_PERMISSIONS.*` verbs. UI gating complements — never replaces — backend `MerchelloAuthorizationPolicies.*` enforcement.
- **SVG & Icon Sanitization (`shared/utils/sanitize-svg.ts`):** Never pass raw provider `iconSvg` / `iconHtml` directly to `unsafeHTML(...)`. Always sanitize through `sanitizeSvg` / `sanitizeIconHtml` (DOMPurify with SVG profile, stripping `<script>`, event handlers, and `javascript:` URIs).
- **Masked Provider Secrets (`shared/utils/provider-secret.ts`):** Backend config APIs return masked sentinels (`"********"`). Use `MASKED_PROVIDER_SECRET`, `isMaskedSecretPlaceholder`, and `getUpdatedSecretValue` in every provider configuration modal so saving non-secret fields never overwrites stored credentials with literal `"********"`.
- **Untrusted HTML Previews:** Render HTML email previews in `<iframe sandbox="" .srcdoc=${...}>` (never grant `allow-same-origin` or `allow-scripts`).
