import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  ApiKeyModalData,
  ApiKeyModalValue,
  CommerceApiKeyPermissionOptionDto,
} from "@api-keys/types/api-keys.types.js";
import type { StoreSummaryDto } from "@stores/types/store.types.js";
import { ALL_STORES_TOKEN, getActiveStoreId } from "@stores/services/active-store.store.js";
import { MerchelloApi } from "@api/merchello-api.js";
import "@shared/components/load-error.element.js";
import { formatCalendarDay, formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

type ExpirationPreset = "never" | "30" | "90" | "365" | "custom";

const ALL_STORES_VALUE = "__all__";

@customElement("merchello-api-key-modal")
export class MerchelloApiKeyModalElement extends UmbModalBaseElement<
  ApiKeyModalData,
  ApiKeyModalValue
> {
  @state() private _name = "";
  @state() private _description = "";
  @state() private _selectedStoreValue = ALL_STORES_VALUE;
  @state() private _stores: StoreSummaryDto[] = [];
  @state() private _canSelectAllStores = true;
  @state() private _isLoadingStores = false;
  @state() private _storesLoadError: string | null = null;
  @state() private _selectedPermissions: string[] = [];
  @state() private _rateLimitPerMinute = 120;
  @state() private _expirationPreset: ExpirationPreset = "never";
  @state() private _customExpiryDate = "";
  @state() private _ipAllowlistText = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;

  private get _isEditMode(): boolean {
    return !!this.data?.apiKey && !this._isReadOnly;
  }

  private get _isReadOnly(): boolean {
    return Boolean(this.data?.readonly && this.data?.apiKey);
  }

  private get _availablePermissions(): CommerceApiKeyPermissionOptionDto[] {
    return this.data?.permissions ?? [];
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;

    const existing = this.data?.apiKey;
    if (existing) {
      this._name = existing.name;
      this._description = existing.description ?? "";
      this._selectedStoreValue = existing.storeId ?? ALL_STORES_VALUE;
      this._selectedPermissions = [...existing.permissions];
      this._rateLimitPerMinute = existing.rateLimitPerMinute;
      this._ipAllowlistText = existing.allowedIpCidrs.join("\n");
      if (existing.expiresAtUtc) {
        this._expirationPreset = "custom";
        this._customExpiryDate = existing.expiresAtUtc.slice(0, 10);
      } else {
        this._expirationPreset = "never";
      }
    } else {
      this._isLoadingStores = true;
      void this._loadAccessibleStores();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadAccessibleStores(): Promise<void> {
    this._isLoadingStores = true;
    try {
      const { data, error } = await MerchelloApi.getAccessibleStores();
      if (!this.#isConnected) return;

      // Without the stores the key would be saved for all stores
      this._storesLoadError = data ? null : (error?.message ?? "");
      if (!data) return;

      this._stores = data.stores ?? [];
      this._canSelectAllStores = data.hasAccessToAllActiveStores ?? data.canViewAllStores;

      const activeStoreId = getActiveStoreId();
      const matchedActiveStore =
        activeStoreId && activeStoreId.toLowerCase() !== ALL_STORES_TOKEN
          ? this._stores.find((s) => s.id.toLowerCase() === activeStoreId.toLowerCase())
          : undefined;
      const matchedDefaultStore = data.defaultStoreId
        ? this._stores.find((s) => s.id.toLowerCase() === data.defaultStoreId?.toLowerCase())
        : undefined;

      if (matchedActiveStore) {
        this._selectedStoreValue = matchedActiveStore.id;
      } else if (!this._canSelectAllStores && this._stores.length > 0) {
        this._selectedStoreValue = matchedDefaultStore?.id ?? this._stores[0].id;
      } else if (this._stores.length === 1) {
        this._selectedStoreValue = this._stores[0].id;
      } else {
        this._selectedStoreValue = ALL_STORES_VALUE;
      }
    } finally {
      if (this.#isConnected) {
        this._isLoadingStores = false;
      }
    }
  }

  private _getTodayUtcDate(): string {
    return new Date().toISOString().slice(0, 10);
  }

  private _getGroupedPermissions(): Array<[string, CommerceApiKeyPermissionOptionDto[]]> {
    const groups = new Map<string, CommerceApiKeyPermissionOptionDto[]>();
    for (const option of this._availablePermissions) {
      const existing = groups.get(option.group) ?? [];
      existing.push(option);
      groups.set(option.group, existing);
    }
    return [...groups.entries()];
  }

  private _getNonAssignablePermissions(): string[] {
    const availableVerbs = new Set(this._availablePermissions.map((opt) => opt.verb));
    return this._selectedPermissions.filter((verb) => !availableVerbs.has(verb));
  }

  private _togglePermission(verb: string): void {
    if (this._isReadOnly) return;
    if (this._selectedPermissions.includes(verb)) {
      this._selectedPermissions = this._selectedPermissions.filter((p) => p !== verb);
    } else {
      this._selectedPermissions = [...this._selectedPermissions, verb];
    }
  }

  private _selectAllInGroup(options: CommerceApiKeyPermissionOptionDto[]): void {
    if (this._isReadOnly) return;
    const set = new Set(this._selectedPermissions);
    for (const opt of options) {
      set.add(opt.verb);
    }
    this._selectedPermissions = [...set];
  }

  private _clearGroup(options: CommerceApiKeyPermissionOptionDto[]): void {
    if (this._isReadOnly) return;
    const toRemove = new Set(options.map((o) => o.verb));
    this._selectedPermissions = this._selectedPermissions.filter((p) => !toRemove.has(p));
  }

  private _parseIpAllowlist(): string[] {
    return this._ipAllowlistText
      .split(/[\n,;]+/)
      .map((entry) => entry.trim())
      .filter((entry) => entry.length > 0);
  }

  private _computeExpirationPayload(): {
    expiresInDays?: number | null;
    expiresAtUtc?: string | null;
    clearExpiration?: boolean;
    error?: string;
  } {
    if (this._expirationPreset === "never") {
      return { clearExpiration: true, expiresInDays: null, expiresAtUtc: null };
    }

    if (this._expirationPreset === "custom") {
      if (!this._customExpiryDate.trim()) {
        return {
          error: localizeTerm(
            this,
            "merchelloApiKeys_validationCustomDateRequired",
            "Choose a valid future expiration date.",
          ),
        };
      }
      const parsed = new Date(`${this._customExpiryDate.trim()}T23:59:59Z`);
      if (Number.isNaN(parsed.getTime()) || parsed.getTime() <= Date.now()) {
        return {
          error: localizeTerm(
            this,
            "merchelloApiKeys_validationCustomDateRequired",
            "Choose a valid future expiration date.",
          ),
        };
      }
      return { expiresAtUtc: parsed.toISOString(), clearExpiration: false };
    }

    const days = Number(this._expirationPreset);
    if (this._isEditMode) {
      const target = new Date(Date.now() + days * 86_400_000);
      return { expiresAtUtc: target.toISOString(), clearExpiration: false };
    }

    return { expiresInDays: days };
  }

  private _handleFormSubmit(e: Event): void {
    e.preventDefault();
    if (
      this._isReadOnly ||
      this._isSaving ||
      this._isLoadingStores ||
      this._getNonAssignablePermissions().length > 0
    ) {
      return;
    }
    void this._handleSave();
  }

  private async _handleSave(): Promise<void> {
    if (this._isReadOnly || this._isLoadingStores || this._storesLoadError !== null || this._getNonAssignablePermissions().length > 0) {
      return;
    }
    this._errorMessage = null;

    const trimmedName = this._name.trim();
    if (!trimmedName) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloApiKeys_validationNameRequired",
        "Key name is required.",
      );
      return;
    }

    if (this._selectedPermissions.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloApiKeys_validationPermissionsRequired",
        "Select at least one permission scope.",
      );
      return;
    }

    if (
      !Number.isFinite(this._rateLimitPerMinute) ||
      this._rateLimitPerMinute < 1 ||
      this._rateLimitPerMinute > 10_000
    ) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloApiKeys_validationRateLimitRange",
        "Rate limit must be between 1 and 10,000 requests per minute.",
      );
      return;
    }

    const expiry = this._computeExpirationPayload();
    if (expiry.error) {
      this._errorMessage = expiry.error;
      return;
    }

    const ipCidrs = this._parseIpAllowlist();

    this._isSaving = true;
    try {
      if (this._isEditMode && this.data?.apiKey) {
        const { error } = await MerchelloApi.updateCommerceApiKey(this.data.apiKey.id, {
          name: trimmedName,
          description: this._description.trim(),
          permissions: this._selectedPermissions,
          rateLimitPerMinute: Math.round(this._rateLimitPerMinute),
          allowedIpCidrs: ipCidrs,
          expiresAtUtc: expiry.expiresAtUtc ?? null,
          clearExpiration: expiry.clearExpiration ?? false,
        });

        if (!this.#isConnected) return;
        if (error) {
          this._errorMessage = error.message;
          return;
        }

        this.value = { saved: true, updatedName: trimmedName };
        this.modalContext?.submit();
      } else {
        const storeId =
          this._selectedStoreValue === ALL_STORES_VALUE ? null : this._selectedStoreValue;

        const { data, error } = await MerchelloApi.createCommerceApiKey({
          name: trimmedName,
          description: this._description.trim() || null,
          storeId,
          permissions: this._selectedPermissions,
          rateLimitPerMinute: Math.round(this._rateLimitPerMinute),
          allowedIpCidrs: ipCidrs,
          expiresInDays: expiry.expiresInDays ?? null,
          expiresAtUtc: expiry.expiresAtUtc ?? null,
        });

        if (!this.#isConnected) return;
        if (error || !data) {
          this._errorMessage =
            error?.message ??
            localizeTerm(this, "merchelloApiKeys_saveFailedHeadline", "Failed to save API key");
          return;
        }

        this.value = { saved: true, createdResult: data };
        this.modalContext?.submit();
      }
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getStoreOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    if (this._isLoadingStores) {
      return [
        {
          name: localizeTerm(this, "merchelloStores_loadingStores", "Loading stores..."),
          value: "",
          selected: true,
        },
      ];
    }
    const options: Array<{ name: string; value: string; selected?: boolean }> = [];
    if (this._canSelectAllStores) {
      options.push({
        name: localizeTerm(this, "merchelloApiKeys_allStoresScope", "All Stores"),
        value: ALL_STORES_VALUE,
        selected: this._selectedStoreValue === ALL_STORES_VALUE,
      });
    }
    for (const store of this._stores) {
      options.push({
        name: `${store.displayName} (${store.storeKey})`,
        value: store.id,
        selected: this._selectedStoreValue === store.id,
      });
    }
    return options;
  }

  private _getExpirationOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloApiKeys_expiresNever", "Never expires"),
        value: "never",
        selected: this._expirationPreset === "never",
      },
      {
        name: localizeTerm(this, "merchelloApiKeys_expires30Days", "30 days"),
        value: "30",
        selected: this._expirationPreset === "30",
      },
      {
        name: localizeTerm(this, "merchelloApiKeys_expires90Days", "90 days"),
        value: "90",
        selected: this._expirationPreset === "90",
      },
      {
        name: localizeTerm(this, "merchelloApiKeys_expires1Year", "1 year"),
        value: "365",
        selected: this._expirationPreset === "365",
      },
      {
        name: localizeTerm(this, "merchelloApiKeys_expiresCustomDate", "Custom date"),
        value: "custom",
        selected: this._expirationPreset === "custom",
      },
    ];
  }

  private _renderReadOnlyView(): unknown {
    const apiKey = this.data?.apiKey;
    if (!apiKey) return nothing;

    const permissionLabelMap = new Map(
      this._availablePermissions.map((opt) => [opt.verb, opt]),
    );
    const storeScopeText =
      apiKey.storeId && apiKey.storeName
        ? apiKey.storeName
        : localizeTerm(this, "merchelloApiKeys_allStoresScope", "All Stores");

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloApiKeys_sectionGeneral", "Key Overview")}>
        <div class="readonly-grid">
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_nameLabel", "Key Name")}</span>
            <span class="readonly-value">${apiKey.name}</span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_colStatus", "Status")}</span>
            <span class="readonly-value">
              <span class="badge ${apiKey.statusCssClass}">
                ${localizeStatusLabel(this, apiKey.statusLabel, apiKey.statusCssClass)}
              </span>
            </span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_keyPrefixLabel", "Key Prefix")}</span>
            <span class="readonly-value"><code class="mono-code">${apiKey.keyPrefix}…</code></span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_storeScopeLabel", "Store Scope")}</span>
            <span class="readonly-value">
              <span class="badge ${apiKey.storeId ? "badge-default" : "badge-info"}">${storeScopeText}</span>
            </span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_colRateLimit", "Rate Limit")}</span>
            <span class="readonly-value">
              ${localizeTerm(
                this,
                "merchelloApiKeys_rateLimitValue",
                "%0%/min",
                formatNumber(apiKey.rateLimitPerMinute, 0),
              )}
            </span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_colExpires", "Expires")}</span>
            <span class="readonly-value">
              ${apiKey.expiresAtUtc
                ? formatCalendarDay(apiKey.expiresAtUtc)
                : localizeTerm(this, "merchelloApiKeys_expiresNever", "Never expires")}
            </span>
          </div>
          ${apiKey.description
            ? html`
                <div class="readonly-item full-span">
                  <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_descriptionLabel", "Description")}</span>
                  <span class="readonly-value">${apiKey.description}</span>
                </div>
              `
            : nothing}
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloCommon_created", "Created")}</span>
            <span class="readonly-value">
              ${formatDateTime(apiKey.dateCreatedUtc)}
              ${apiKey.createdByUserName ? ` · ${apiKey.createdByUserName}` : ""}
            </span>
          </div>
          <div class="readonly-item">
            <span class="readonly-label">${localizeTerm(this, "merchelloApiKeys_colLastUsed", "Last Used")}</span>
            <span class="readonly-value">
              ${apiKey.lastUsedAtUtc
                ? formatDateTime(apiKey.lastUsedAtUtc)
                : localizeTerm(this, "merchelloCommon_never", "Never")}
            </span>
          </div>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloApiKeys_permissionsLabel", "Permissions")}>
        ${apiKey.permissions.length === 0
          ? html`<p class="muted-hint">—</p>`
          : html`
              <div class="scope-pill-list">
                ${apiKey.permissions.map((verb) => {
                  const meta = permissionLabelMap.get(verb);
                  return html`
                    <div class="scope-pill-item">
                      <strong>${meta?.label ?? verb}</strong>
                      <code class="mono-code">${verb}</code>
                      ${meta?.description ? html`<span class="perm-desc-inline">${meta.description}</span>` : nothing}
                    </div>
                  `;
                })}
              </div>
            `}
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloApiKeys_ipAllowlistLabel", "IP / CIDR Allowlist (Optional)")}>
        ${apiKey.allowedIpCidrs.length === 0
          ? html`
              <p class="muted-hint">
                ${localizeTerm(
                  this,
                  "merchelloApiKeys_ipAllowlistUnrestricted",
                  "No IP restrictions configured (all source IPs allowed).",
                )}
              </p>
            `
          : html`
              <div class="cidr-list">
                ${apiKey.allowedIpCidrs.map((cidr) => html`<code class="mono-code">${cidr}</code>`)}
              </div>
            `}
      </uui-box>
    `;
  }

  override render() {
    const headline = this._isReadOnly && this.data?.apiKey
      ? localizeTerm(
          this,
          "merchelloApiKeys_modalInspectHeadline",
          "API Key Details: %0%",
          this.data.apiKey.name,
        )
      : this._isEditMode && this.data?.apiKey
        ? localizeTerm(
            this,
            "merchelloApiKeys_modalEditHeadline",
            "Edit API Key: %0%",
            this.data.apiKey.name,
          )
        : localizeTerm(this, "merchelloApiKeys_modalCreateHeadline", "Create M2M Admin API Key");

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    const saveLabel = this._isEditMode
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : localizeTerm(this, "merchelloApiKeys_createKey", "Create API Key");

    if (this._isReadOnly) {
      return html`
        <umb-body-layout headline=${headline}>
          <div id="main">${this._renderReadOnlyView()}</div>
          <div slot="actions">
            <uui-button look="secondary" label=${closeLabel} @click=${this._handleCancel}>
              ${closeLabel}
            </uui-button>
          </div>
        </umb-body-layout>
      `;
    }

    const groupedPermissions = this._getGroupedPermissions();
    const nonAssignablePermissions = this._getNonAssignablePermissions();

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._storesLoadError !== null
            ? html`<merchello-load-error
                .message=${this._storesLoadError}
                @retry=${this._loadAccessibleStores}></merchello-load-error>`
            : nothing}
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
            : nothing}

          <uui-form>
            <form id="api-key-form" class="form-stack" @submit=${this._handleFormSubmit}>
              <uui-box headline=${localizeTerm(this, "merchelloApiKeys_sectionGeneral", "Key Overview")}>
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloApiKeys_nameLabel", "Key Name")}
                  description=${localizeTerm(
                    this,
                    "merchelloApiKeys_nameDescription",
                    "Friendly identifier for the integration (for example, ERP Inventory Sync).",
                  )}
                  mandatory>
                  <div slot="editor">
                    <uui-input
                      ${umbFocus()}
                      .value=${this._name}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloApiKeys_namePlaceholder",
                        "e.g. ERP Order Sync",
                      )}
                      label=${localizeTerm(this, "merchelloApiKeys_nameLabel", "Key Name")}
                      required
                      @input=${(e: Event) => {
                        this._name = (e.target as HTMLInputElement).value;
                      }}>
                    </uui-input>
                  </div>
                </umb-property-layout>

                <umb-property-layout
                  label=${localizeTerm(this, "merchelloApiKeys_descriptionLabel", "Description")}
                  description=${localizeTerm(
                    this,
                    "merchelloApiKeys_descriptionDescription",
                    "Optional notes about where this key is deployed or who owns it.",
                  )}>
                  <div slot="editor">
                    <uui-textarea
                      rows="2"
                      .value=${this._description}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloApiKeys_descriptionPlaceholder",
                        "Optional notes...",
                      )}
                      label=${localizeTerm(this, "merchelloApiKeys_descriptionLabel", "Description")}
                      @input=${(e: Event) => {
                        this._description = (e.target as HTMLTextAreaElement).value;
                      }}>
                    </uui-textarea>
                  </div>
                </umb-property-layout>

                <umb-property-layout
                  label=${localizeTerm(this, "merchelloApiKeys_storeScopeLabel", "Store Scope")}
                  description=${this._isEditMode
                    ? localizeTerm(
                        this,
                        "merchelloApiKeys_storeScopeImmutableHint",
                        "Store scope cannot be changed after creation. Create a new key to change store scope.",
                      )
                    : localizeTerm(
                        this,
                        "merchelloApiKeys_storeScopeDescription",
                        "Pin this key to a single store or allow access across all stores (when permitted).",
                      )}>
                  <div slot="editor">
                    ${this._isEditMode && this.data?.apiKey
                      ? html`
                          <span class="readonly-scope">
                            ${this.data.apiKey.storeId && this.data.apiKey.storeName
                              ? this.data.apiKey.storeName
                              : localizeTerm(this, "merchelloApiKeys_allStoresScope", "All Stores")}
                          </span>
                        `
                      : html`
                          <uui-select
                            label=${localizeTerm(this, "merchelloApiKeys_storeScopeLabel", "Store Scope")}
                            ?disabled=${this._isLoadingStores}
                            .options=${this._getStoreOptions()}
                            @change=${(e: Event) => {
                              this._selectedStoreValue = (e.target as HTMLSelectElement).value;
                            }}>
                          </uui-select>
                        `}
                  </div>
                </umb-property-layout>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloApiKeys_permissionsLabel", "Permissions")}>
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloApiKeys_permissionsLabel", "Permissions")}
                  description=${localizeTerm(
                    this,
                    "merchelloApiKeys_permissionsDescription",
                    "Select the minimum Merchello RBAC scopes required. Refund execution is restricted to human Backoffice users.",
                  )}
                  mandatory>
                  <div slot="editor">
                    ${nonAssignablePermissions.length > 0
                      ? html`
                          <div class="non-assignable-box" role="note">
                            <p class="non-assignable-title">
                              ${localizeTerm(
                                this,
                                "merchelloApiKeys_nonAssignableScopesWarning",
                                "This key also includes scopes outside your assignable permissions. Modifying this key requires an administrator who holds all of its existing scopes.",
                              )}
                            </p>
                            <div class="cidr-list">
                              ${nonAssignablePermissions.map(
                                (verb) => html`<code class="mono-code">${verb}</code>`,
                              )}
                            </div>
                          </div>
                        `
                      : nothing}
                    ${groupedPermissions.length === 0
                      ? html`<p class="muted-hint">${localizeTerm(
                          this,
                          "merchelloApiKeys_noAssignablePermissions",
                          "You do not have any assignable Merchello permissions.",
                        )}</p>`
                      : html`
                          <div class="permission-groups">
                            ${groupedPermissions.map(
                              ([groupName, options]) => html`
                                <div class="permission-group">
                                  <div class="permission-group-header">
                                    <strong>${groupName}</strong>
                                    <div class="group-actions">
                                      <uui-button
                                        look="secondary"
                                        compact
                                        label=${localizeTerm(this, "merchelloApiKeys_selectAllGroup", "Select all")}
                                        @click=${() => this._selectAllInGroup(options)}>
                                        ${localizeTerm(this, "merchelloApiKeys_selectAllGroup", "Select all")}
                                      </uui-button>
                                      <uui-button
                                        look="secondary"
                                        compact
                                        label=${localizeTerm(this, "merchelloApiKeys_clearGroup", "Clear")}
                                        @click=${() => this._clearGroup(options)}>
                                        ${localizeTerm(this, "merchelloApiKeys_clearGroup", "Clear")}
                                      </uui-button>
                                    </div>
                                  </div>
                                  <div class="permission-items">
                                    ${options.map(
                                      (opt) => html`
                                        <div class="permission-item">
                                          <uui-checkbox
                                            label=${opt.label}
                                            .checked=${this._selectedPermissions.includes(opt.verb)}
                                            @change=${() => this._togglePermission(opt.verb)}>
                                            <span class="perm-label">${opt.label}</span>
                                          </uui-checkbox>
                                          <span class="perm-desc">${opt.description}</span>
                                        </div>
                                      `,
                                    )}
                                  </div>
                                </div>
                              `,
                            )}
                          </div>
                        `}
                  </div>
                </umb-property-layout>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloApiKeys_sectionSecurity", "Security & Limits")}>
                <div class="form-row-group">
                  <umb-property-layout
                    label=${localizeTerm(
                      this,
                      "merchelloApiKeys_rateLimitLabel",
                      "Rate Limit (requests / minute)",
                    )}
                    description=${localizeTerm(
                      this,
                      "merchelloApiKeys_rateLimitDescription",
                      "Sliding-window per-key limit enforced on every Backoffice API request (1–10,000).",
                    )}>
                    <div slot="editor">
                      <uui-input
                        type="number"
                        min="1"
                        max="10000"
                        .value=${String(this._rateLimitPerMinute)}
                        label=${localizeTerm(
                          this,
                          "merchelloApiKeys_rateLimitLabel",
                          "Rate Limit (requests / minute)",
                        )}
                        @input=${(e: Event) => {
                          const parsed = Number((e.target as HTMLInputElement).value);
                          this._rateLimitPerMinute = Number.isNaN(parsed) ? 0 : parsed;
                        }}>
                      </uui-input>
                    </div>
                  </umb-property-layout>

                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloApiKeys_expirationLabel", "Expiration")}
                    description=${localizeTerm(
                      this,
                      "merchelloApiKeys_expirationDescription",
                      "Optional expiry date after which the key stops authenticating automatically.",
                    )}>
                    <div slot="editor" class="expiration-editor">
                      <uui-select
                        label=${localizeTerm(this, "merchelloApiKeys_expirationLabel", "Expiration")}
                        .options=${this._getExpirationOptions()}
                        @change=${(e: Event) => {
                          this._expirationPreset = (e.target as HTMLSelectElement).value as ExpirationPreset;
                        }}>
                      </uui-select>
                      ${this._expirationPreset === "custom"
                        ? html`
                            <uui-input
                              type="date"
                              min=${this._getTodayUtcDate()}
                              .value=${this._customExpiryDate}
                              label=${localizeTerm(
                                this,
                                "merchelloApiKeys_customExpiryDateLabel",
                                "Custom Expiration Date (UTC)",
                              )}
                              @input=${(e: Event) => {
                                this._customExpiryDate = (e.target as HTMLInputElement).value;
                              }}>
                            </uui-input>
                            <span class="muted-hint">
                              ${localizeTerm(
                                this,
                                "merchelloApiKeys_customExpiryUtcHint",
                                "Evaluated in UTC (expires at 23:59:59 UTC on the selected date).",
                              )}
                            </span>
                          `
                        : nothing}
                    </div>
                  </umb-property-layout>
                </div>

                <umb-property-layout
                  label=${localizeTerm(
                    this,
                    "merchelloApiKeys_ipAllowlistLabel",
                    "IP / CIDR Allowlist (Optional)",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloApiKeys_ipAllowlistDescription",
                    "Restrict authentication to specific IPv4/IPv6 addresses or CIDR blocks (one per line or comma-separated). Leave blank to allow any IP.",
                  )}>
                  <div slot="editor">
                    <uui-textarea
                      rows="3"
                      .value=${this._ipAllowlistText}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloApiKeys_ipAllowlistPlaceholder",
                        "203.0.113.10\n10.0.0.0/8",
                      )}
                      label=${localizeTerm(
                        this,
                        "merchelloApiKeys_ipAllowlistLabel",
                        "IP / CIDR Allowlist (Optional)",
                      )}
                      @input=${(e: Event) => {
                        this._ipAllowlistText = (e.target as HTMLTextAreaElement).value;
                      }}>
                    </uui-textarea>
                  </div>
                </umb-property-layout>
              </uui-box>
            </form>
          </uui-form>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            ?disabled=${this._isSaving}
            label=${cancelLabel}
            @click=${this._handleCancel}>
            ${cancelLabel}
          </uui-button>
          <uui-button
            type="submit"
            form="api-key-form"
            look="primary"
            color="positive"
            ?disabled=${this._isSaving ||
            this._isLoadingStores ||
            this._storesLoadError !== null ||
            nonAssignablePermissions.length > 0}
            .state=${this._isSaving ? "waiting" : undefined}
            label=${saveLabel}>
            ${saveLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    badgeStyles,
    css`
      :host {
        --merchello-modal-min-width: 0;
        min-width: 0;
        width: 100%;
      }

      .form-stack {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .form-row-group {
        grid-template-columns: 1fr;
      }

      .error-banner {
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .readonly-scope {
        display: inline-block;
        padding: 4px 10px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        font-weight: 500;
      }

      .readonly-grid {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      .readonly-item {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .readonly-item.full-span {
        grid-column: 1 / -1;
      }

      .readonly-label {
        font-size: 0.75rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .readonly-value {
        font-size: 0.88rem;
        word-break: break-word;
      }

      .mono-code {
        font-family: monospace;
        font-size: 0.78rem;
        padding: 2px 6px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
      }

      .scope-pill-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .scope-pill-item {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .perm-desc-inline {
        flex: 1 1 100%;
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
      }

      .cidr-list {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .non-assignable-box {
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        background: color-mix(
          in srgb,
          var(--merchello-color-warning-status-background, #8a6500) 12%,
          var(--uui-color-surface)
        );
      }

      .non-assignable-title {
        margin: 0 0 var(--uui-size-space-2) 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .permission-groups {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .permission-group {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
      }

      .permission-group-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-2);
      }

      .group-actions {
        display: flex;
        gap: var(--uui-size-space-1);
      }

      .permission-items {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .permission-item {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .perm-label {
        font-weight: 500;
      }

      .perm-desc {
        margin-inline-start: 24px;
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
      }

      .expiration-editor {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .muted-hint {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloApiKeyModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-api-key-modal": MerchelloApiKeyModalElement;
  }
}
