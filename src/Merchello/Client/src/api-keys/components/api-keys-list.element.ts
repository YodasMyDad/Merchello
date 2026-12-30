import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type {
  CommerceApiKeyDto,
  CommerceApiKeyPermissionOptionDto,
  CreateCommerceApiKeyResultDto,
} from "@api-keys/types/api-keys.types.js";
import { MERCHELLO_API_KEY_MODAL } from "@api-keys/modals/api-key-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { formatCalendarDay, formatRelativeDate, formatNumber } from "@shared/utils/formatting.js";
import { getStoreSettingsTabHref } from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";

type ApiKeyFilterTab = "all" | "active" | "inactive";

@customElement("merchello-api-keys-list")
export class MerchelloApiKeysListElement extends UmbElementMixin(LitElement) {
  @state() private _keys: CommerceApiKeyDto[] = [];
  @state() private _assignablePermissions: CommerceApiKeyPermissionOptionDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _searchTerm = "";
  @state() private _activeTab: ApiKeyFilterTab = "all";
  @state() private _revealedResult: CreateCommerceApiKeyResultDto | null = null;
  @state() private _busyKeyId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._revealedResult = null;
    void this._loadData();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadData(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const [keysResponse, permissionsResponse] = await Promise.all([
      MerchelloApi.getCommerceApiKeys(),
      MerchelloApi.getCommerceApiKeyPermissions(),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (keysResponse.error) {
      this._errorMessage = keysResponse.error.message;
      this._isLoading = false;
      return;
    }

    this._keys = keysResponse.data?.items ?? [];
    if (permissionsResponse.data) {
      this._assignablePermissions = permissionsResponse.data;
    }
    this._isLoading = false;
  }

  private _getFilteredKeys(): CommerceApiKeyDto[] {
    const query = this._searchTerm.trim().toLowerCase();
    return this._keys.filter((key) => {
      if (this._activeTab === "active" && !key.isActive) {
        return false;
      }
      if (this._activeTab === "inactive" && key.isActive) {
        return false;
      }
      if (!query) {
        return true;
      }
      return (
        key.name.toLowerCase().includes(query) ||
        key.keyPrefix.toLowerCase().includes(query) ||
        (key.description?.toLowerCase().includes(query) ?? false) ||
        (key.storeName?.toLowerCase().includes(query) ?? false)
      );
    });
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._searchTerm = input.value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private _handleTabChange(tab: ApiKeyFilterTab): void {
    this._activeTab = tab;
  }

  private async _handleCreate(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_API_KEY_MODAL, {
      data: {
        permissions: this._assignablePermissions,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected || !result?.saved) return;

    if (result.createdResult) {
      this._revealedResult = result.createdResult;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloApiKeys_createdHeadline", "API key created"),
          message: localizeTerm(
            this,
            "merchelloApiKeys_createdMessage",
            'API key "%0%" was created. Copy the secret from the banner above.',
            result.createdResult.apiKey.name,
          ),
        },
      });
    }

    await this._loadData();
  }

  private _handleInspect(apiKey: CommerceApiKeyDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_API_KEY_MODAL, {
      data: {
        apiKey,
        permissions: this._assignablePermissions,
        readonly: true,
      },
    });
  }

  private async _handleEdit(apiKey: CommerceApiKeyDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_API_KEY_MODAL, {
      data: {
        apiKey,
        permissions: this._assignablePermissions,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected || !result?.saved) return;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_updatedHeadline", "API key updated"),
        message: localizeTerm(
          this,
          "merchelloApiKeys_updatedMessage",
          'API key "%0%" has been updated.',
          result.updatedName || apiKey.name,
        ),
      },
    });

    await this._loadData();
  }

  private async _handleRotate(apiKey: CommerceApiKeyDto): Promise<void> {
    if (!this.#modalManager || this._busyKeyId) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_rotateConfirmHeadline", "Rotate API key"),
        content: localizeTerm(
          this,
          "merchelloApiKeys_rotateConfirmContent",
          'Rotate "%0%"? The current secret will stop working immediately and a new key will be displayed once.',
          apiKey.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloApiKeys_rotate", "Rotate"),
        color: "warning",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._busyKeyId = apiKey.id;
    const { data, error } = await MerchelloApi.rotateCommerceApiKey(apiKey.id);
    if (!this.#isConnected) return;
    this._busyKeyId = null;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloApiKeys_rotateFailedHeadline",
            "Failed to rotate API key",
          ),
          message: error?.message ?? "",
        },
      });
      return;
    }

    this._revealedResult = data;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_rotatedHeadline", "API key rotated"),
        message: localizeTerm(
          this,
          "merchelloApiKeys_rotatedMessage",
          'A new secret has been issued for "%0%". Copy it from the banner above.',
          data.apiKey.name,
        ),
      },
    });

    await this._loadData();
  }

  private async _handleRevoke(apiKey: CommerceApiKeyDto): Promise<void> {
    if (!this.#modalManager || this._busyKeyId) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_revokeConfirmHeadline", "Revoke API key"),
        content: localizeTerm(
          this,
          "merchelloApiKeys_revokeConfirmContent",
          'Permanently revoke "%0%"? Any integration using this key will immediately receive 401 Unauthorized.',
          apiKey.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloApiKeys_revoke", "Revoke"),
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._busyKeyId = apiKey.id;
    const { error } = await MerchelloApi.revokeCommerceApiKey(apiKey.id);
    if (!this.#isConnected) return;
    this._busyKeyId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloApiKeys_revokeFailedHeadline",
            "Failed to revoke API key",
          ),
          message: error.message,
        },
      });
      return;
    }

    if (this._revealedResult?.apiKey.id === apiKey.id) {
      this._revealedResult = null;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_revokedHeadline", "API key revoked"),
        message: localizeTerm(
          this,
          "merchelloApiKeys_revokedMessage",
          'API key "%0%" has been revoked.',
          apiKey.name,
        ),
      },
    });

    await this._loadData();
  }

  private async _handleDelete(apiKey: CommerceApiKeyDto): Promise<void> {
    if (!this.#modalManager || this._busyKeyId) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_deleteConfirmHeadline", "Delete API key"),
        content: localizeTerm(
          this,
          "merchelloApiKeys_deleteConfirmContent",
          'Permanently delete the inactive API key record "%0%"? This action cannot be undone.',
          apiKey.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._busyKeyId = apiKey.id;
    const { error } = await MerchelloApi.deleteCommerceApiKey(apiKey.id);
    if (!this.#isConnected) return;
    this._busyKeyId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloApiKeys_deletedHeadline", "API key deleted"),
        message: localizeTerm(
          this,
          "merchelloApiKeys_deletedMessage",
          'API key "%0%" has been deleted.',
          apiKey.name,
        ),
      },
    });

    await this._loadData();
  }

  private async _handleCopySecret(plaintextKey: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(plaintextKey);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloApiKeys_keyCopiedHeadline", "API key copied"),
          message: localizeTerm(
            this,
            "merchelloApiKeys_keyCopiedMessage",
            "The M2M Admin API key has been copied to your clipboard.",
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloApiKeys_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloApiKeys_copyFailedMessage",
            "Clipboard access is unavailable. Copy the key manually from the field above.",
          ),
        },
      });
    }
  }

  private _renderSecretBanner(): unknown {
    if (!this._revealedResult) return nothing;
    const { apiKey, plaintextKey } = this._revealedResult;
    const copyLabel = localizeTerm(this, "merchelloApiKeys_copyKey", "Copy Key");
    const dismissLabel = localizeTerm(this, "merchelloDashboard_dismiss", "Dismiss");

    return html`
      <uui-box
        class="secret-banner"
        headline=${localizeTerm(
          this,
          "merchelloApiKeys_secretBannerHeadline",
          "Copy your new API key now",
        )}>
        <div class="secret-banner-body">
          <p class="secret-warning">
            <strong>${apiKey.name}:</strong>
            ${localizeTerm(
              this,
              "merchelloApiKeys_secretBannerMessage",
              "This secret key is shown only once and cannot be retrieved later. Store it securely in your vault or environment variables.",
            )}
          </p>
          <div class="secret-row">
            <code class="secret-code">${plaintextKey}</code>
            <uui-button
              look="primary"
              color="positive"
              label=${copyLabel}
              @click=${() => this._handleCopySecret(plaintextKey)}>
              <uui-icon name="icon-documents"></uui-icon>
              ${copyLabel}
            </uui-button>
            <uui-button
              look="secondary"
              label=${dismissLabel}
              @click=${() => {
                this._revealedResult = null;
              }}>
              ${dismissLabel}
            </uui-button>
          </div>
          <p class="secret-usage-hint">
            ${localizeTerm(
              this,
              "merchelloApiKeys_secretUsageHint",
              "Send this key via the X-Merchello-Api-Key header or Authorization: Bearer header.",
            )}
          </p>
        </div>
      </uui-box>
    `;
  }

  private _renderFilters(canWriteSettings: boolean): unknown {
    const createLabel = localizeTerm(this, "merchelloApiKeys_createKey", "Create API Key");
    const allLabel = localizeTerm(this, "merchelloApiKeys_tabAll", "All");
    const activeLabel = localizeTerm(this, "merchelloApiKeys_tabActive", "Active");
    const inactiveLabel = localizeTerm(this, "merchelloApiKeys_tabInactive", "Revoked / Expired");

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(
                this,
                "merchelloApiKeys_searchPlaceholder",
                "Search by name or prefix...",
              )}
              .value=${this._searchTerm}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloApiKeys_searchLabel", "Search API keys")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloEmail_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <div class="header-actions">
            ${canWriteSettings
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${createLabel}
                    @click=${this._handleCreate}>
                    <uui-icon name="icon-add"></uui-icon>
                    ${createLabel}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <uui-tab-group class="tabs">
          <uui-tab
            label=${allLabel}
            ?active=${this._activeTab === "all"}
            @click=${() => this._handleTabChange("all")}>
            ${allLabel}
          </uui-tab>
          <uui-tab
            label=${activeLabel}
            ?active=${this._activeTab === "active"}
            @click=${() => this._handleTabChange("active")}>
            ${activeLabel}
          </uui-tab>
          <uui-tab
            label=${inactiveLabel}
            ?active=${this._activeTab === "inactive"}
            @click=${() => this._handleTabChange("inactive")}>
            ${inactiveLabel}
          </uui-tab>
        </uui-tab-group>
      </div>
    `;
  }

  private _renderRow(key: CommerceApiKeyDto, canWriteSettings: boolean): unknown {
    const scopeCount = key.permissions.length;
    const scopeLabel =
      scopeCount === 1
        ? localizeTerm(this, "merchelloApiKeys_permissionCountSingular", "%0% scope", 1)
        : localizeTerm(this, "merchelloApiKeys_permissionCountPlural", "%0% scopes", scopeCount);
    const isBusy = this._busyKeyId === key.id;
    const storeScopeText =
      key.storeId && key.storeName
        ? key.storeName
        : localizeTerm(this, "merchelloApiKeys_allStoresScope", "All Stores");

    return html`
      <uui-table-row>
        <uui-table-cell>
          <div class="key-identity">
            <span class="key-name">${key.name}</span>
            <code class="prefix-code">${key.keyPrefix}…</code>
            ${key.description ? html`<span class="key-desc">${key.description}</span>` : nothing}
            <div class="key-meta">
              ${key.createdByUserName
                ? html`<span>${localizeTerm(this, "merchelloApiKeys_createdBy", "Created by %0%", key.createdByUserName)}</span>`
                : nothing}
              ${key.allowedIpCidrs.length > 0
                ? html`<span class="badge badge-info">${localizeTerm(this, "merchelloApiKeys_ipRestrictedBadge", "%0% IP rule(s)", key.allowedIpCidrs.length)}</span>`
                : nothing}
            </div>
          </div>
        </uui-table-cell>
        <uui-table-cell class="nowrap-col">
          <span class="badge ${key.storeId ? "badge-default" : "badge-info"}">${storeScopeText}</span>
        </uui-table-cell>
        <uui-table-cell class="nowrap-col">
          <button
            type="button"
            class="scope-summary-btn"
            title=${key.permissions.join(", ")}
            @click=${() => this._handleInspect(key)}>
            ${scopeLabel}
          </button>
        </uui-table-cell>
        <uui-table-cell class="numeric-col">
          ${localizeTerm(
            this,
            "merchelloApiKeys_rateLimitValue",
            "%0%/min",
            formatNumber(key.rateLimitPerMinute, 0),
          )}
        </uui-table-cell>
        <uui-table-cell class="date-col">
          ${key.lastUsedAtUtc
            ? formatRelativeDate(key.lastUsedAtUtc)
            : localizeTerm(this, "merchelloCommon_never", "Never")}
        </uui-table-cell>
        <uui-table-cell class="date-col">
          ${key.expiresAtUtc
            ? formatCalendarDay(key.expiresAtUtc)
            : localizeTerm(this, "merchelloApiKeys_neverExpires", "Never")}
        </uui-table-cell>
        <uui-table-cell class="nowrap-col">
          <span class="badge ${key.statusCssClass}">
            ${localizeStatusLabel(this, key.statusLabel, key.statusCssClass)}
          </span>
        </uui-table-cell>
        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              ?disabled=${isBusy}
              label=${localizeTerm(this, "merchelloApiKeys_viewNamed", "View %0%", key.name)}
              title=${localizeTerm(this, "merchelloApiKeys_viewNamed", "View %0%", key.name)}
              @click=${() => this._handleInspect(key)}>
              <uui-icon name="icon-eye"></uui-icon>
            </uui-button>
            ${canWriteSettings
              ? key.isActive
                ? html`
                    <uui-button
                      look="secondary"
                      compact
                      ?disabled=${isBusy}
                      label=${localizeTerm(this, "merchelloApiKeys_editNamed", "Edit %0%", key.name)}
                      title=${localizeTerm(this, "merchelloApiKeys_editNamed", "Edit %0%", key.name)}
                      @click=${() => this._handleEdit(key)}>
                      <uui-icon name="icon-edit"></uui-icon>
                    </uui-button>
                    <uui-button
                      look="secondary"
                      compact
                      ?disabled=${isBusy}
                      label=${localizeTerm(this, "merchelloApiKeys_rotateNamed", "Rotate %0%", key.name)}
                      title=${localizeTerm(this, "merchelloApiKeys_rotateNamed", "Rotate %0%", key.name)}
                      @click=${() => this._handleRotate(key)}>
                      <uui-icon name="icon-refresh"></uui-icon>
                    </uui-button>
                    <uui-button
                      look="secondary"
                      compact
                      color="danger"
                      ?disabled=${isBusy}
                      label=${localizeTerm(this, "merchelloApiKeys_revokeNamed", "Revoke %0%", key.name)}
                      title=${localizeTerm(this, "merchelloApiKeys_revokeNamed", "Revoke %0%", key.name)}
                      @click=${() => this._handleRevoke(key)}>
                      <uui-icon name="icon-block"></uui-icon>
                    </uui-button>
                  `
                : html`
                    <uui-button
                      look="secondary"
                      compact
                      color="danger"
                      ?disabled=${isBusy}
                      label=${localizeTerm(this, "merchelloApiKeys_deleteNamed", "Delete %0%", key.name)}
                      title=${localizeTerm(this, "merchelloApiKeys_deleteNamed", "Delete %0%", key.name)}
                      @click=${() => this._handleDelete(key)}>
                      <uui-icon name="icon-trash"></uui-icon>
                    </uui-button>
                  `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderContent(canWriteSettings: boolean): unknown {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloApiKeys_couldNotLoadHeadline",
            "Could not load API keys",
          )}>
          <div class="error-content">
            <p>${this._errorMessage}</p>
            <uui-button look="secondary" label=${retryLabel} @click=${this._loadData}>
              ${retryLabel}
            </uui-button>
          </div>
        </uui-box>
      `;
    }

    const filtered = this._getFilteredKeys();
    if (filtered.length === 0) {
      if (this._keys.length > 0) {
        return html`
          <merchello-empty-state
            icon="icon-search"
            headline=${localizeTerm(
              this,
              "merchelloApiKeys_noMatchesHeadline",
              "No matching API keys",
            )}
            message=${localizeTerm(
              this,
              "merchelloApiKeys_noMatchesMessage",
              "Try adjusting your search or status filter.",
            )}>
          </merchello-empty-state>
        `;
      }

      return html`
        <merchello-empty-state
          icon="icon-key"
          headline=${localizeTerm(
            this,
            "merchelloApiKeys_emptyHeadline",
            "No API keys created yet",
          )}
          message=${localizeTerm(
            this,
            "merchelloApiKeys_emptyMessage",
            "Create a scoped M2M Admin API key to authenticate ERP systems, warehouses, or custom integrations without an Umbraco user session.",
          )}>
        </merchello-empty-state>
      `;
    }

    return html`
      <div class="table-container">
        <uui-table class="merchello-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colName", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colStoreScope", "Store Scope")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colPermissions", "Permissions")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloApiKeys_colRateLimit", "Rate Limit")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colLastUsed", "Last Used")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colExpires", "Expires")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloApiKeys_colStatus", "Status")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${filtered.map((key) => this._renderRow(key, canWriteSettings))}
        </uui-table>
      </div>
    `;
  }

  override render() {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="layout-container">
          <p class="intro-text">
            ${localizeTerm(
              this,
              "merchelloApiKeys_intro",
              "Manage scoped machine-to-machine (M2M) Admin API keys for ERP sync, headless integrations, and automated backoffice workflows.",
            )}
          </p>
          <div class="mcp-distinction-banner" role="note">
            <uui-icon name="icon-info"></uui-icon>
            <span>
              ${localizeTerm(
                this,
                "merchelloApiKeys_mcpDistinctionText",
                "These M2M Admin API keys authenticate backend services against Merchello's REST API. For AI assistants (Claude, ChatGPT, IDE agents), manage read/stage MCP keys in",
              )}
              <a class="inline-link" href=${getStoreSettingsTabHref("mcp")}>
                ${localizeTerm(this, "merchelloApiKeys_mcpSettingsLink", "Store Settings > AI & MCP")}
              </a>.
            </span>
          </div>
          ${this._renderSecretBanner()}
          ${this._renderFilters(canWriteSettings)}
          ${this._renderContent(canWriteSettings)}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .intro-text {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .mcp-distinction-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        font-size: var(--uui-type-small-size);
        line-height: 1.45;
      }

      .mcp-distinction-banner uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-interactive);
      }

      .inline-link {
        color: var(--uui-color-interactive);
        font-weight: 600;
        text-decoration: underline;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
        align-items: flex-start;
      }

      .secret-banner {
        border-inline-start: 4px solid var(--uui-color-positive-standalone);
      }

      .secret-banner-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .secret-warning {
        margin: 0;
      }

      .secret-row {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .secret-code {
        flex: 1 1 320px;
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        font-family: monospace;
        font-size: 0.85rem;
        word-break: break-all;
        user-select: all;
      }

      .secret-usage-hint {
        margin: 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .merchello-table {
        --uui-table-cell-padding: var(--uui-size-space-3) var(--uui-size-space-2);
        font-size: 0.85rem;
      }

      .key-identity {
        display: flex;
        flex-direction: column;
        gap: 2px;
        min-width: 145px;
      }

      .key-name {
        font-weight: 600;
      }

      .key-desc {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .key-meta {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .prefix-code {
        align-self: flex-start;
        font-family: monospace;
        font-size: 0.76rem;
        background: var(--uui-color-surface-alt);
        padding: 1px 5px;
        border-radius: var(--uui-border-radius);
      }

      .date-col {
        font-size: 0.78rem;
        white-space: normal;
        line-height: 1.3;
      }

      .scope-summary-btn {
        background: none;
        border: none;
        padding: 2px 4px;
        margin: -2px -4px;
        border-radius: var(--uui-border-radius);
        font: inherit;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-interactive);
        text-decoration: underline dotted var(--uui-color-border-emphasis);
        cursor: pointer;
      }

      .scope-summary-btn:hover {
        text-decoration: underline solid currentColor;
      }

      .scope-summary-btn:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
      }
    `,
  ];
}

export default MerchelloApiKeysListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-api-keys-list": MerchelloApiKeysListElement;
  }
}
