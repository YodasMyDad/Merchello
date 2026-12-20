import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_ACCOUNT_ACTIVATION_MODAL } from "@customers/modals/account-activation-modal.token.js";
import { formatNumber } from "@shared/utils/formatting.js";
import {
  MERCHELLO_DATA_SYNC_STUDIO_CONTEXT,
  type MerchelloProductImportExportWorkspaceContext,
} from "@product-import-export/contexts/product-import-export-workspace.context.js";
import {
  DataSyncEntityType,
  type DataSyncMigrationOverviewDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  canImportDataSyncEntity,
  getEntityLabel,
  getFirstPermittedImportEntity,
  getMigrationPipelineSteps,
  triggerBlobDownload,
} from "@product-import-export/utils/data-sync-helpers.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

const SHOPIFY_PULL_ENTITIES: readonly DataSyncEntityType[] = [
  DataSyncEntityType.Products,
  DataSyncEntityType.Inventory,
  DataSyncEntityType.Customers,
  DataSyncEntityType.Orders,
  DataSyncEntityType.Shipping,
];

@customElement("merchello-data-sync-migration-hub")
export class MerchelloDataSyncMigrationHubElement extends UmbElementMixin(LitElement) {
  @state() private _overview: DataSyncMigrationOverviewDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  // Shopify Admin GraphQL API direct pull state (token kept in memory only)
  @state() private _shopifyDomain = "";
  @state() private _shopifyToken = "";
  @state() private _shopifyEntity: DataSyncEntityType = DataSyncEntityType.Products;
  @state() private _shopifyIncludeArchived = true;
  @state() private _isPullingShopify = false;
  @state() private _shopifyPullError: string | null = null;

  #studioContext?: MerchelloProductImportExportWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadGeneration = 0;
  #userSelectedShopifyEntity = false;

  #handleStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this.#loadGeneration++;
    this._overview = null;
    this._errorMessage = null;
    this._shopifyPullError = null;
    void this._loadOverview();
  };

  private get _canImportAny(): boolean {
    return this.#permissions.hasAny([
      MERCHELLO_PERMISSIONS.catalogWrite,
      MERCHELLO_PERMISSIONS.customersWrite,
      MERCHELLO_PERMISSIONS.ordersWrite,
      MERCHELLO_PERMISSIONS.settingsWrite,
      MERCHELLO_PERMISSIONS.reviewsWrite,
    ]);
  }

  private _canImport(entityType: DataSyncEntityType): boolean {
    return canImportDataSyncEntity(this.#permissions, entityType);
  }

  private get _canWriteCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
  }

  constructor() {
    super();
    this.consumeContext(MERCHELLO_DATA_SYNC_STUDIO_CONTEXT, (ctx) => {
      this.#studioContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._ensurePermittedShopifyEntity();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._loadOverview();
  }

  protected override willUpdate(changedProperties: Map<PropertyKey, unknown>): void {
    super.willUpdate(changedProperties);
    this._ensurePermittedShopifyEntity();
  }

  private _ensurePermittedShopifyEntity(): void {
    if (this.#userSelectedShopifyEntity || this._canImport(this._shopifyEntity)) {
      return;
    }
    const firstPermitted = getFirstPermittedImportEntity(this.#permissions, SHOPIFY_PULL_ENTITIES);
    if (firstPermitted !== null) {
      this._shopifyEntity = firstPermitted;
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadOverview(): Promise<void> {
    const generation = ++this.#loadGeneration;
    this._isLoading = true;
    this._errorMessage = null;
    const { data, error } = await MerchelloApi.getDataSyncOverview();
    if (!this.#isConnected || generation !== this.#loadGeneration) return;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_failedToLoadOverview", "Failed to load migration overview.");
      this._isLoading = false;
      return;
    }

    this._overview = data;
    this._isLoading = false;
  }

  private _openEntityImport(entityType: DataSyncEntityType): void {
    this.#studioContext?.openWorkbenchForEntity(entityType);
  }

  private async _openAccountActivationModal(): Promise<void> {
    if (!this._canWriteCustomers || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_ACCOUNT_ACTIVATION_MODAL, {
      data: { mode: "bulk" },
    });
    const result = await modal?.onSubmit().catch(() => undefined);
    if (this.#isConnected && result && result.sentCount > 0) {
      void this._loadOverview();
    }
  }

  private async _downloadTemplate(entityType: DataSyncEntityType): Promise<void> {
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncTemplate(entityType);
    if (!this.#isConnected) return;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_templateDownloadFailedHeadline", "Template download failed"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_unableToDownloadTemplate", "Unable to download template."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, fileName ?? `merchello-${getEntityLabel(entityType).toLowerCase()}-template.csv`);
  }

  private async _handleShopifyPull(event: SubmitEvent): Promise<void> {
    event.preventDefault();
    if (!this._canImport(this._shopifyEntity)) {
      return;
    }
    if (!this._shopifyDomain.trim() || !this._shopifyToken.trim()) {
      this._shopifyPullError = localizeTerm(
        this,
        "merchelloImportExport_shopifyCredsRequired",
        "Enter both your Shopify store domain and read-only Admin API access token.",
      );
      return;
    }

    this._isPullingShopify = true;
    this._shopifyPullError = null;

    const { data, error } = await MerchelloApi.pullShopifyApiSession({
      storeDomain: this._shopifyDomain.trim(),
      accessToken: this._shopifyToken.trim(),
      entityType: this._shopifyEntity,
      includeArchived: this._shopifyIncludeArchived,
    });

    if (!this.#isConnected) return;
    this._isPullingShopify = false;

    if (error || !data) {
      this._shopifyPullError =
        error?.message ?? localizeTerm(this, "merchelloImportExport_shopifyPullFailed", "Failed to pull records from Shopify Admin API.");
      return;
    }

    // Clear token from memory once staged into workbench
    this._shopifyToken = "";
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloImportExport_pulledFromShopifyHeadline", "Pulled from Shopify"),
        message: localizeTerm(
          this,
          "merchelloImportExport_pulledFromShopifyMessage",
          "Staged %0% %1% into the Import Workbench for review.",
          formatNumber(data.distinctEntityCount, 0),
          getEntityLabel(data.entityType).toLowerCase(),
        ),
      },
    });
    this.#studioContext?.openWorkbenchWithSession(data);
  }

  override render() {
    if (this._isLoading) {
      return html`
        <div class="hub-page">
          <div class="loading-state">
            <uui-loader></uui-loader>
            <span>${localizeTerm(this, "merchelloImportExport_loadingStudio", "Loading Store Migration Studio...")}</span>
          </div>
        </div>
      `;
    }

    if (this._errorMessage || !this._overview) {
      return html`
        <div class="hub-page">
          <uui-box headline=${localizeTerm(this, "merchelloImportExport_unableToLoadOverview", "Unable to load overview")} role="alert">
            <p class="error-text">${this._errorMessage ?? localizeTerm(this, "merchelloImportExport_unexpectedError", "Unexpected error.")}</p>
            <uui-button
              label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              look="secondary"
              @click=${this._loadOverview}>
              ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            </uui-button>
          </uui-box>
        </div>
      `;
    }

    const overview = this._overview;
    const steps = getMigrationPipelineSteps(overview);
    const defaultWorkbenchEntity =
      steps.find((step) => step.isRecommendedNext && this._canImport(step.entityType))?.entityType ??
      getFirstPermittedImportEntity(this.#permissions);

    return html`
      <div class="hub-page">
        <div class="hero-header">
          <div>
            <h2>${localizeTerm(this, "merchelloImportExport_studioHeadline", "Store Migration Studio")}</h2>
            <p class="subtitle">
              ${localizeTerm(
                this,
                "merchelloImportExport_studioSubtitle",
                "Move products, inventory, customers, and complete historical orders from Shopify or any CSV source with pre-flight encoding & data hygiene checks, inline repair, dry-run diff previews, and one-click rollback.",
              )}
            </p>
          </div>
          <div class="hero-actions">
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_refreshOverviewAria", "Refresh overview")}
              look="secondary"
              @click=${this._loadOverview}>
              <uui-icon name="icon-refresh"></uui-icon>
              ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            </uui-button>
            ${this._canImportAny && defaultWorkbenchEntity !== null
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_openImportWorkbench", "Open Import Workbench")}
                    look="primary"
                    color="positive"
                    @click=${() => this._openEntityImport(defaultWorkbenchEntity)}>
                    <uui-icon name="icon-page-up"></uui-icon>
                    ${localizeTerm(this, "merchelloImportExport_openImportWorkbench", "Open Import Workbench")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <div class="kpi-strip">
          <div class="kpi-card">
            <span class="kpi-label">${localizeTerm(this, "merchelloImportExport_kpiCatalogue", "Catalogue")}</span>
            <strong class="kpi-value">${formatNumber(overview.productRootCount, 0)}</strong>
            <span class="kpi-sub">
              ${overview.variantCount === 1
                ? localizeTerm(this, "merchelloImportExport_countVariantSingular", "%0% variant", formatNumber(overview.variantCount, 0))
                : localizeTerm(this, "merchelloImportExport_countVariantPlural", "%0% variants", formatNumber(overview.variantCount, 0))}
            </span>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">${localizeTerm(this, "merchello_customers", "Customers")}</span>
            <strong class="kpi-value">${formatNumber(overview.customerCount, 0)}</strong>
            <span class="kpi-sub">
              ${overview.customerAddressCount === 1
                ? localizeTerm(this, "merchelloImportExport_savedAddressSingular", "%0% saved address", formatNumber(overview.customerAddressCount, 0))
                : localizeTerm(this, "merchelloImportExport_savedAddressPlural", "%0% saved addresses", formatNumber(overview.customerAddressCount, 0))}
            </span>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">${localizeTerm(this, "merchello_orders", "Orders")}</span>
            <strong class="kpi-value">${formatNumber(overview.totalInvoiceCount, 0)}</strong>
            <span class="kpi-sub">
              ${localizeTerm(this, "merchelloImportExport_importedViaStudioCount", "%0% imported via studio", formatNumber(overview.importedInvoiceCount, 0))}
            </span>
          </div>
          <div class="kpi-card">
            <span class="kpi-label">${localizeTerm(this, "merchelloImportExport_kpiStoreDefaults", "Store Defaults")}</span>
            <strong class="kpi-value">${overview.storeCurrencyCode}</strong>
            <span class="kpi-sub">
              ${localizeTerm(this, "merchelloImportExport_invoicePrefixLabel", "Invoice prefix: %0%", overview.invoiceNumberPrefix)}
            </span>
          </div>
        </div>

        <uui-box headline=${localizeTerm(this, "merchelloImportExport_guidedOrderHeadline", "Guided 6-Step Migration Order")}>
          <p class="box-intro">
            ${localizeTerm(
              this,
              "merchelloImportExport_guidedOrderIntro",
              "Import in this exact order so inventory links to variants, customers link to saved addresses, and historical orders link 100% to both customers and your catalogue.",
            )}
          </p>
          <div class="pipeline-grid">
            ${steps.map(
              (step) => html`
                <div class="step-card ${step.isRecommendedNext ? "recommended" : ""}">
                  <div class="step-card-top">
                    <span class="step-number">${localizeTerm(this, "merchelloImportExport_stepNumber", "Step %0%", step.stepNumber)}</span>
                    ${step.isComplete
                      ? html`<uui-tag color="positive" look="primary">${localizeTerm(this, "merchelloImportExport_badgeDataPresent", "Data Present")}</uui-tag>`
                      : step.isRecommendedNext
                        ? html`<uui-tag color="default" look="primary">${localizeTerm(this, "merchelloImportExport_badgeRecommendedNext", "Recommended Next")}</uui-tag>`
                        : html`<uui-tag look="secondary">${localizeTerm(this, "merchelloImportExport_badgeReady", "Ready")}</uui-tag>`}
                  </div>
                  <div class="step-title-row">
                    <uui-icon name=${step.icon}></uui-icon>
                    <h3>${step.title}</h3>
                  </div>
                  <p class="step-desc">${step.subtitle}</p>
                  <div class="step-count">${step.countLabel}</div>
                  <div class="step-actions">
                    ${this._canImport(step.entityType)
                      ? html`
                          <uui-button
                            label=${localizeTerm(this, "merchelloImportExport_importEntityAria", "Import %0%", step.title)}
                            look=${step.isRecommendedNext ? "primary" : "secondary"}
                            color=${step.isRecommendedNext ? "positive" : "default"}
                            @click=${() => this._openEntityImport(step.entityType)}>
                            ${localizeTerm(this, "merchelloImportExport_importEntityButton", "Import %0%", getEntityLabel(step.entityType))}
                          </uui-button>
                        `
                      : nothing}
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_downloadTemplateAria", "Download %0% CSV template", step.title)}
                      look="outline"
                      compact
                      @click=${() => this._downloadTemplate(step.entityType)}>
                      ${localizeTerm(this, "merchelloImportExport_templateCsvButton", "Template CSV")}
                    </uui-button>
                  </div>
                </div>
              `
            )}
          </div>
        </uui-box>

        ${this._canWriteCustomers && overview.customerCount > 0
          ? this._renderAccountActivationBox(overview)
          : nothing}

        <div class="two-col">
          <uui-box headline=${localizeTerm(this, "merchelloImportExport_shopifyPullHeadline", "Direct Shopify Admin API Pull (Optional)")}>
            <p class="box-intro">
              ${localizeTerm(
                this,
                "merchelloImportExport_shopifyPullIntro",
                "Pull live data directly via Shopify's Admin GraphQL API (including order tracking numbers, carrier URLs, HS codes, and all secondary customer addresses) straight into the staged Import Workbench. Your token is used in memory only and never saved to disk or database.",
              )}
            </p>
            ${this._shopifyPullError
              ? html`<div class="alert-danger" role="alert">${this._shopifyPullError}</div>`
              : nothing}
            <form class="shopify-form" @submit=${this._handleShopifyPull}>
              <div class="form-row">
                <uui-label for="shopify-domain" required>
                  ${localizeTerm(this, "merchelloImportExport_shopifyDomainLabel", "Shopify store domain")}
                </uui-label>
                <uui-input
                  id="shopify-domain"
                  label=${localizeTerm(this, "merchelloImportExport_shopifyDomainLabel", "Shopify store domain")}
                  placeholder="your-store.myshopify.com"
                  .value=${this._shopifyDomain}
                  @input=${(e: Event) => {
                    this._shopifyDomain = (e.target as HTMLInputElement).value;
                  }}>
                </uui-input>
              </div>
              <div class="form-row">
                <uui-label for="shopify-token" required>
                  ${localizeTerm(this, "merchelloImportExport_shopifyTokenLabel", "Admin API access token")}
                </uui-label>
                <uui-input
                  id="shopify-token"
                  type="password"
                  label=${localizeTerm(this, "merchelloImportExport_shopifyTokenAria", "Shopify Admin API access token")}
                  placeholder="shpat_..."
                  .value=${this._shopifyToken}
                  @input=${(e: Event) => {
                    this._shopifyToken = (e.target as HTMLInputElement).value;
                  }}>
                </uui-input>
              </div>
              <div class="form-grid-2">
                <div class="form-row">
                  <uui-label for="shopify-entity">
                    ${localizeTerm(this, "merchelloImportExport_entityToPullLabel", "Entity to pull")}
                  </uui-label>
                  <select
                    id="shopify-entity"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_entityToPullAria", "Entity to pull from Shopify")}
                    .value=${String(this._shopifyEntity)}
                    @change=${(e: Event) => {
                      this.#userSelectedShopifyEntity = true;
                      this._shopifyEntity = Number((e.target as HTMLSelectElement).value) as DataSyncEntityType;
                    }}>
                    <option value=${DataSyncEntityType.Products} ?disabled=${!this._canImport(DataSyncEntityType.Products)}>
                      ${localizeTerm(this, "merchelloImportExport_stepProductsTitle", "Products & Media")}
                    </option>
                    <option value=${DataSyncEntityType.Inventory} ?disabled=${!this._canImport(DataSyncEntityType.Inventory)}>
                      ${localizeTerm(this, "merchelloImportExport_stepInventoryTitle", "Warehouse Inventory")}
                    </option>
                    <option value=${DataSyncEntityType.Customers} ?disabled=${!this._canImport(DataSyncEntityType.Customers)}>
                      ${localizeTerm(this, "merchelloImportExport_shopifyEntityCustomers", "Customers & All Addresses")}
                    </option>
                    <option value=${DataSyncEntityType.Orders} ?disabled=${!this._canImport(DataSyncEntityType.Orders)}>
                      ${localizeTerm(this, "merchelloImportExport_shopifyEntityOrders", "Orders, Payments & Tracking")}
                    </option>
                    <option value=${DataSyncEntityType.Shipping} ?disabled=${!this._canImport(DataSyncEntityType.Shipping)}>
                      ${localizeTerm(this, "merchelloImportExport_shopifyEntityShipping", "Shipping Profiles, Zones & Rates")}
                    </option>
                  </select>
                </div>
                <div class="form-row toggle-align">
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloImportExport_includeArchivedAria", "Include draft & archived products")}
                    .checked=${this._shopifyIncludeArchived}
                    @change=${(e: Event) => {
                      this._shopifyIncludeArchived = (e.target as HTMLInputElement).checked;
                    }}>
                    ${localizeTerm(this, "merchelloImportExport_includeArchivedLabel", "Include archived")}
                  </uui-toggle>
                </div>
              </div>
              <div class="form-actions">
                <uui-button
                  type="submit"
                  label=${localizeTerm(this, "merchelloImportExport_pullIntoWorkbenchAria", "Pull from Shopify into Workbench")}
                  look="primary"
                  ?disabled=${this._isPullingShopify || !this._canImport(this._shopifyEntity)}>
                  ${this._isPullingShopify
                    ? localizeTerm(this, "merchelloImportExport_pullingFromShopify", "Pulling from Shopify...")
                    : localizeTerm(this, "merchelloImportExport_pullIntoWorkbenchButton", "Pull into Workbench")}
                </uui-button>
              </div>
            </form>
          </uui-box>

          <uui-box headline=${localizeTerm(this, "merchelloImportExport_checklistHeadline", "Shopify CSV Export Checklist")}>
            <ul class="checklist">
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistProductsTitle", "1. Products CSV:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistProductsBody",
                  "Shopify Admin -> Products -> Export -> All products (Plain CSV). Merchello automatically recognises 2025/2026 Shopify headers (Variant Barcodes, packed dimensions, Markets columns, and metafields) and downloads embedded cdn.shopify.com images inside HTML descriptions.",
                )}
              </li>
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistInventoryTitle", "2. Inventory CSV:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistInventoryBody",
                  "Products -> Inventory -> Export -> All variants / All locations.",
                )}
              </li>
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistCustomersTitle", "3. Customers CSV:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistCustomersBody",
                  "Customers -> Export -> All customers (Plain CSV). Avoid opening CSVs in Excel before upload so EAN barcodes and international phone numbers stay intact.",
                )}
              </li>
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistOrdersTitle", "4. Orders CSV:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistOrdersBody",
                  "Orders -> Export -> All orders (Plain CSV). Historical orders preserve original order numbers, never email customers, never decrement stock, and reconcile FX rounding cleanly.",
                )}
              </li>
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistShippingTitle", "5. Shipping Profiles:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistShippingBody",
                  "Shopify does not export shipping to CSV — use Direct Shopify Admin API Pull (read_shipping scope) to pull zones & rates automatically, or download and edit the Shipping CSV template.",
                )}
              </li>
              <li>
                <strong>${localizeTerm(this, "merchelloImportExport_checklistReviewsTitle", "6. Product Reviews CSV:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_checklistReviewsBody",
                  "Export reviews from Judge.me, REVIEWS.io, Feefo, or Trustpilot as CSV. Merchello auto-detects columns, links products by handle or SKU, cross-matches verified buyers against imported orders, and downloads customer review photos locally.",
                )}
              </li>
            </ul>
            <div class="checklist-tip">
              <strong>${localizeTerm(this, "merchelloImportExport_urlTipTitle", "URL Preservation Tip:")}</strong>
              ${localizeTerm(
                this,
                "merchelloImportExport_urlTipBody",
                "Merchello routes /products/your-handle natively when Preserve Source Prefix is selected — keeping 100% of your existing Google SEO URLs intact with zero broken links.",
              )}
            </div>
          </uui-box>
        </div>
      </div>
    `;
  }

  private _renderAccountActivationBox(overview: DataSyncMigrationOverviewDto) {
    const pendingCount = overview.pendingActivationCustomerCount;
    const hasPendingCount = typeof pendingCount === "number";
    const hasPending = hasPendingCount && pendingCount > 0;
    const allActivated = hasPendingCount && pendingCount === 0;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_postMigrationActivationHeadline", "Post-Migration: Customer Account Activation")}>
        <div class="activation-banner">
          <div class="activation-copy">
            ${hasPending
              ? html`
                  <div class="activation-status-row">
                    <span class="activation-pill activation-pill-pending">
                      ${pendingCount === 1
                        ? localizeTerm(
                            this,
                            "merchelloImportExport_pendingActivationSingular",
                            "%0% customer awaiting activation",
                            formatNumber(pendingCount, 0),
                          )
                        : localizeTerm(
                            this,
                            "merchelloImportExport_pendingActivationPlural",
                            "%0% customers awaiting activation",
                            formatNumber(pendingCount, 0),
                          )}
                    </span>
                  </div>
                `
              : allActivated
                ? html`
                    <div class="activation-status-row">
                      <uui-tag color="positive" look="secondary">
                        ${localizeTerm(this, "merchelloImportExport_allCustomersActivatedBadge", "All accounts active")}
                      </uui-tag>
                    </div>
                  `
                : nothing}
            <p class="box-intro activation-intro">
              ${allActivated
                ? localizeTerm(
                    this,
                    "merchelloImportExport_allCustomersActivatedBody",
                    "All imported customers already have active store accounts. You can still review activation status or send invites if needed.",
                  )
                : localizeTerm(
                    this,
                    "merchelloImportExport_postMigrationActivationPlainBody",
                    "Shopify and legacy platforms cannot export customer passwords. Send secure, single-use activation invites in waves so imported customers can choose a password and claim their historical orders safely.",
                  )}
            </p>
          </div>
          <div class="activation-actions">
            <uui-button
              look=${hasPending ? "primary" : "secondary"}
              color=${hasPending ? "positive" : "default"}
              label=${localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
              @click=${() => void this._openAccountActivationModal()}>
              <uui-icon name="icon-message"></uui-icon>
              ${allActivated
                ? localizeTerm(this, "merchelloImportExport_manageActivationInvites", "Manage activation invites")
                : localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
            </uui-button>
          </div>
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .hub-page {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      max-width: 1440px;
    }

    .loading-state {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-6);
      color: var(--uui-color-text-alt);
    }

    .hero-header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .hero-header h2 {
      margin: 0 0 var(--uui-size-space-1) 0;
      font-size: var(--uui-type-h4-size);
    }

    .subtitle {
      margin: 0;
      color: var(--uui-color-text-alt);
      max-width: 780px;
      line-height: 1.5;
    }

    .hero-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .kpi-strip {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .kpi-card {
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .kpi-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
      letter-spacing: 0.04em;
    }

    .kpi-value {
      font-size: 1.6rem;
      line-height: 1.2;
    }

    .kpi-sub {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .box-intro {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }

    .pipeline-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .step-card {
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .step-card.recommended {
      border-color: var(--uui-color-positive);
      box-shadow: inset 0 0 0 1px var(--uui-color-positive);
    }

    .step-card-top {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
    }

    .step-number {
      font-size: var(--uui-type-small-size);
      font-weight: 700;
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
    }

    .step-title-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .step-title-row h3 {
      margin: 0;
      font-size: var(--uui-type-h5-size);
    }

    .step-desc {
      margin: 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      line-height: 1.45;
      flex: 1;
    }

    .step-count {
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .step-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .two-col {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(400px, 1fr));
      gap: var(--uui-size-space-5);
      align-items: start;
    }

    .shopify-form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .form-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .form-row uui-input {
      width: 100%;
    }

    .form-grid-2 {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: var(--uui-size-space-3);
      align-items: end;
    }

    .toggle-align {
      padding-bottom: var(--uui-size-space-1);
    }

    .native-select {
      width: 100%;
      padding: 8px 10px;
      border: 1px solid var(--uui-color-border-standalone);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
    }

    .form-actions {
      margin-top: var(--uui-size-space-2);
    }

    .alert-danger {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: var(--uui-type-small-size);
    }

    .checklist {
      margin: 0;
      padding-inline-start: 1.25rem;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      line-height: 1.5;
      font-size: var(--uui-type-small-size);
    }

    .checklist-tip {
      margin-top: var(--uui-size-space-4);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border-inline-start: 3px solid var(--uui-color-positive);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .error-text {
      color: var(--uui-color-danger);
    }

    .activation-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .activation-copy {
      flex: 1;
      min-width: 280px;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .activation-status-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .activation-pill {
      display: inline-block;
      padding: 2px 10px;
      border-radius: 12px;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .activation-pill-pending {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #ffffff;
    }

    .activation-intro {
      margin-bottom: 0;
    }

    .activation-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }
  `;
}

export default MerchelloDataSyncMigrationHubElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-migration-hub": MerchelloDataSyncMigrationHubElement;
  }
}
