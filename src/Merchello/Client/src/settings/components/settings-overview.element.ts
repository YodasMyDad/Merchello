import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  getCurrencySymbol,
  refreshStoreSettings,
  requestMerchelloTreeReload,
} from "@api/store-settings.js";
import type { EmailSmtpStatusDto } from "@email/types/email.types.js";
import type { StoreConfigurationDto } from "@settings/types/store-configuration.types.js";
import {
  SETTINGS_AREAS,
  type SettingsAreaDefinition,
  type SettingsAreaKey,
} from "@settings/types/settings-area.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  MERCHELLO_STORE_CHANGED_EVENT,
  setActiveStore,
} from "@stores/services/active-store.store.js";
import { formatStoreModeLabel } from "@stores/types/store.types.js";
import {
  getConfigSyncHref,
  getStoreSettingsTabHref,
  getStoresListHref,
} from "@shared/utils/navigation.js";
import { overviewHubStyles } from "@shared/styles/overview-hub.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@seed-data/components/seed-data-workspace.element.js";

interface SettingsAreaSummary {
  tags: Array<{ text: string; color?: "positive" | "warning" | "default" }>;
}

@customElement("merchello-settings-overview")
export class MerchelloSettingsOverviewElement extends UmbElementMixin(LitElement) {
  @state()
  private _isLoading = true;

  @state()
  private _showSeedData = false;

  @state()
  private _configuration: StoreConfigurationDto | null = null;

  @state()
  private _smtpStatus: EmailSmtpStatusDto | null = null;

  @state()
  private _customStatusCount: number | null = null;

  @state()
  private _docTemplateCount: number | null = null;

  #storeController = new MerchelloActiveStoreController(this);
  #isConnected = false;
  #loadRequestId = 0;

  #onStoreChanged = (): void => {
    if (this.#isConnected) {
      void this._loadOverview();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this._loadOverview();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
  }

  private async _loadOverview(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;

    const [seedRes, configRes, smtpRes, statusesRes, templatesRes] = await Promise.all([
      MerchelloApi.getSeedDataStatus().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getStoreConfiguration().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getEmailSmtpStatus().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getCustomOrderStatuses().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getDocumentTemplates().catch(() => ({ data: undefined, error: undefined })),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    this._showSeedData = seedRes.data?.isEnabled === true && seedRes.data?.isInstalled === false;
    this._configuration = configRes.data ?? null;
    this._smtpStatus = smtpRes.data ?? null;
    this._customStatusCount = statusesRes.data?.length ?? null;
    this._docTemplateCount = templatesRes.data?.length ?? null;
    this._isLoading = false;
  }

  private async _onSeedDataInstalled(): Promise<void> {
    this._showSeedData = false;
    await refreshStoreSettings();
    if (!this.#isConnected) return;
    requestMerchelloTreeReload(this);
    await this._loadOverview();
  }

  private _getSummaryForArea(key: SettingsAreaKey): SettingsAreaSummary | null {
    const config = this._configuration;
    if (!config && key !== "orders") return null;

    switch (key) {
      case "general": {
        if (!config) return null;
        const modeLabel =
          config.store.storeMode === "simple"
            ? localizeTerm(this, "merchelloDashboard_simpleMode", "Simple Mode")
            : localizeTerm(this, "merchelloDashboard_enterpriseMode", "Enterprise Mode");
        const taxMode = config.store.pricesIncludeTax
          ? localizeTerm(this, "merchelloSettings_overviewGrossPricing", "Gross pricing")
          : localizeTerm(this, "merchelloSettings_overviewNetPricing", "Net pricing");
        const currencySymbol =
          this.#storeController.activeStore?.storeCurrencySymbol || getCurrencySymbol();
        return {
          tags: [
            { text: `${config.store.storeCurrencyCode} (${currencySymbol})` },
            { text: modeLabel },
            { text: taxMode },
          ],
        };
      }
      case "orders": {
        const tags: SettingsAreaSummary["tags"] = [];
        if (this._customStatusCount !== null) {
          tags.push({
            text:
              this._customStatusCount === 1
                ? localizeTerm(
                    this,
                    "merchelloSettings_overviewCustomStatusSingular",
                    "%0% custom status",
                    this._customStatusCount,
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_overviewCustomStatusPlural",
                    "%0% custom statuses",
                    this._customStatusCount,
                  ),
          });
        }
        if (this._docTemplateCount !== null) {
          tags.push({
            text:
              this._docTemplateCount === 1
                ? localizeTerm(
                    this,
                    "merchelloSettings_overviewTemplateSingular",
                    "%0% template",
                    this._docTemplateCount,
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_overviewTemplatePlural",
                    "%0% templates",
                    this._docTemplateCount,
                  ),
          });
        }
        return tags.length > 0 ? { tags } : null;
      }
      case "checkout": {
        if (!config) return null;
        const abandonedOn = config.abandonedCheckout?.enabled === true;
        return {
          tags: [
            {
              text: abandonedOn
                ? localizeTerm(
                    this,
                    "merchelloSettings_overviewRecoveryEnabled",
                    "Recovery emails on",
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_overviewRecoveryOff",
                    "Recovery emails off",
                  ),
              color: abandonedOn ? "positive" : "default",
            },
          ],
        };
      }
      case "returns-reviews": {
        if (!config) return null;
        const returnsOn = config.returns?.enableCustomerSelfServiceReturns !== false;
        const reviewsOn = config.reviews?.enabled === true;
        return {
          tags: [
            {
              text: returnsOn
                ? localizeTerm(
                    this,
                    "merchelloSettings_overviewReturnsWindow",
                    "%0%-day returns",
                    config.returns?.returnWindowDays ?? 30,
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_overviewReturnsDisabled",
                    "Self-service returns off",
                  ),
              color: returnsOn ? "positive" : "default",
            },
            {
              text: reviewsOn
                ? localizeTerm(this, "merchelloSettings_overviewReviewsOn", "Reviews enabled")
                : localizeTerm(this, "merchelloSettings_overviewReviewsOff", "Reviews disabled"),
              color: reviewsOn ? "positive" : "default",
            },
          ],
        };
      }
      case "email": {
        if (!config) return null;
        const tags: SettingsAreaSummary["tags"] = [];
        if (config.email.defaultFromAddress) {
          tags.push({ text: config.email.defaultFromAddress });
        }
        if (this._smtpStatus) {
          tags.push({
            text: this._smtpStatus.isConfigured
              ? localizeTerm(this, "merchelloSettings_overviewSmtpReady", "SMTP configured")
              : localizeTerm(this, "merchelloSettings_overviewSmtpMissing", "SMTP not configured"),
            color: this._smtpStatus.isConfigured ? "positive" : "warning",
          });
        }
        return tags.length > 0 ? { tags } : null;
      }
      case "integrations": {
        if (!config) return null;
        const ucp = config.ucp;
        const ucpOn = Boolean(
          (ucp?.capabilityCheckout ?? true) ||
            (ucp?.capabilityOrder ?? true) ||
            ucp?.capabilityCart ||
            ucp?.capabilityCatalogSearch ||
            ucp?.capabilityCatalogLookup,
        );
        const mcpOn = config.mcp?.enabled === true;
        return {
          tags: [
            {
              text: ucpOn
                ? localizeTerm(this, "merchelloSettings_overviewUcpOn", "UCP enabled")
                : localizeTerm(this, "merchelloSettings_overviewUcpOff", "UCP disabled"),
              color: ucpOn ? "positive" : "default",
            },
            {
              text: mcpOn
                ? localizeTerm(this, "merchelloSettings_overviewMcpOn", "MCP enabled")
                : localizeTerm(this, "merchelloSettings_overviewMcpOff", "MCP disabled"),
              color: mcpOn ? "positive" : "default",
            },
          ],
        };
      }
    }
  }

  private _renderStoreBanner() {
    const isMultiStore =
      this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const activeStore = this.#storeController.activeStore;
    if (!isMultiStore || !activeStore) return nothing;

    const switchOptions = this.#storeController.stores.map((s) => ({
      name: `${s.displayName} (${s.storeCurrencyCode})`,
      value: s.id,
      selected: s.id.toLowerCase() === activeStore.id.toLowerCase(),
    }));
    const manageStoresLabel = localizeTerm(
      this,
      "merchelloSettings_manageStores",
      "Manage Stores",
    );

    return html`
      <div class="hub-store-banner" role="status">
        <div class="hub-store-banner-left">
          <div class="hub-store-banner-icon">
            <uui-icon name="icon-globe-alt"></uui-icon>
          </div>
          <div class="hub-store-banner-copy">
            <span class="hub-store-banner-kicker">
              ${localizeTerm(
                this,
                "merchelloSettings_perStoreConfigKicker",
                "Per-store configuration",
              )}
            </span>
            <div class="hub-store-banner-title">
              <strong>${activeStore.displayName}</strong>
              <code class="hub-store-key">${activeStore.storeKey}</code>
              <uui-tag look="secondary">
                ${activeStore.storeCurrencyCode} (${activeStore.storeCurrencySymbol})
              </uui-tag>
              <uui-tag look="secondary">${formatStoreModeLabel(activeStore.storeMode)}</uui-tag>
              ${activeStore.isDefault
                ? html`<uui-tag color="positive" look="primary">
                    ${localizeTerm(this, "merchelloCommon_default", "Default")}
                  </uui-tag>`
                : nothing}
            </div>
          </div>
        </div>
        <div class="hub-store-banner-actions">
          ${this.#storeController.canSwitchStores
            ? html`
                <uui-select
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_switchStoreToConfigureLabel",
                    "Switch store to configure",
                  )}
                  .options=${switchOptions}
                  @change=${(e: Event) =>
                    void setActiveStore((e.target as HTMLSelectElement).value)}>
                </uui-select>
              `
            : nothing}
          <uui-button look="outline" compact label=${manageStoresLabel} href=${getStoresListHref()}>
            ${manageStoresLabel}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderAreaCard(area: SettingsAreaDefinition) {
    const title = localizeTerm(this, area.labelKey, area.fallbackLabel);
    const description = localizeTerm(this, area.descriptionKey, area.fallbackDescription);
    const summary = this._getSummaryForArea(area.key);

    return html`
      <a class="hub-card" href=${getStoreSettingsTabHref(area.defaultTab)}>
        <div class="hub-card-header">
          <div class="hub-card-icon">
            <umb-icon name=${area.icon}></umb-icon>
          </div>
          <div class="hub-card-title-group">
            <h3 class="hub-card-title">${title}</h3>
          </div>
          <uui-icon class="hub-card-arrow" name="icon-navigation-right"></uui-icon>
        </div>

        <p class="hub-card-description">${description}</p>

        <div class="hub-card-footer">
          ${this._isLoading && !summary
            ? html`
                <span class="hub-loading-dot">
                  ${localizeTerm(this, "merchelloCommon_loading", "Loading...")}
                </span>
              `
            : summary
              ? summary.tags.map(
                  (tag) => html`
                    <uui-tag look="secondary" color=${tag.color ?? "default"}>
                      ${tag.text}
                    </uui-tag>
                  `,
                )
              : nothing}
        </div>
      </a>
    `;
  }

  override render() {
    const configSyncLabel = localizeTerm(
      this,
      "merchelloSettings_tabConfigSync",
      "Config Sync",
    );

    return html`
      <div class="hub-container">
        ${this._renderStoreBanner()}

        ${this._showSeedData
          ? html`
              <merchello-seed-data-workspace
                @seed-data-installed=${this._onSeedDataInstalled}>
              </merchello-seed-data-workspace>
            `
          : nothing}

        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_overviewHeadline",
            "Store Configuration",
          )}>
          <div slot="header-actions">
            <uui-button look="outline" compact label=${configSyncLabel} href=${getConfigSyncHref()}>
              <uui-icon name="icon-sync"></uui-icon>
              ${configSyncLabel}
            </uui-button>
          </div>

          <p class="hub-intro">
            ${localizeTerm(
              this,
              "merchelloSettings_overviewIntro",
              "Choose a settings area below or expand Store Settings in the sidebar to configure store identity, policies, checkout, documents, returns, branding, and integrations.",
            )}
          </p>

          <div class="hub-grid">
            ${SETTINGS_AREAS.map((area) => this._renderAreaCard(area))}
          </div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    overviewHubStyles,
    css`
      uui-tag {
        font-size: 0.75rem;
      }
    `,
  ];
}

export default MerchelloSettingsOverviewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-overview": MerchelloSettingsOverviewElement;
  }
}
