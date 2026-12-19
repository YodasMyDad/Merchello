import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  ApiKeyModalData,
  ApiKeyModalValue,
  CommerceApiKeyPermissionOptionDto,
} from "@api-keys/types/api-keys.types.js";
import type { StoreSummaryDto } from "@stores/types/store.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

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
  @state() private _canViewAllStores = true;
  @state() private _selectedPermissions: string[] = [];
  @state() private _rateLimitPerMinute = 120;
  @state() private _expirationPreset: ExpirationPreset = "never";
  @state() private _customExpiryDate = "";
  @state() private _ipAllowlistText = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;

  private get _isEditMode(): boolean {
    return !!this.data?.apiKey;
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
      void this._loadAccessibleStores();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadAccessibleStores(): Promise<void> {
    const { data } = await MerchelloApi.getAccessibleStores();
    if (!this.#isConnected || !data) return;

    this._stores = data.stores ?? [];
    this._canViewAllStores = data.canViewAllStores;

    if (!this._canViewAllStores && this._stores.length > 0) {
      this._selectedStoreValue = data.defaultStoreId ?? this._stores[0].id;
    } else if (this._stores.length === 1) {
      this._selectedStoreValue = this._stores[0].id;
    }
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

  private _togglePermission(verb: string): void {
    if (this._selectedPermissions.includes(verb)) {
      this._selectedPermissions = this._selectedPermissions.filter((p) => p !== verb);
    } else {
      this._selectedPermissions = [...this._selectedPermissions, verb];
    }
  }

  private _selectAllInGroup(options: CommerceApiKeyPermissionOptionDto[]): void {
    const set = new Set(this._selectedPermissions);
    for (const opt of options) {
      set.add(opt.verb);
    }
    this._selectedPermissions = [...set];
  }

  private _clearGroup(options: CommerceApiKeyPermissionOptionDto[]): void {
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

  private async _handleSave(): Promise<void> {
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
          description: this._description.trim() || null,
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

        this.value = { saved: true };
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
    const options: Array<{ name: string; value: string; selected?: boolean }> = [];
    if (this._canViewAllStores) {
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

  override render() {
    const headline = this._isEditMode && this.data?.apiKey
      ? localizeTerm(
          this,
          "merchelloApiKeys_modalEditHeadline",
          "Edit API Key: %0%",
          this.data.apiKey.name,
        )
      : localizeTerm(this, "merchelloApiKeys_modalCreateHeadline", "Create M2M Admin API Key");

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const saveLabel = this._isEditMode
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : localizeTerm(this, "merchelloApiKeys_createKey", "Create API Key");

    const groupedPermissions = this._getGroupedPermissions();

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
            : nothing}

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
                      .options=${this._getStoreOptions()}
                      @change=${(e: Event) => {
                        this._selectedStoreValue = (e.target as HTMLSelectElement).value;
                      }}>
                    </uui-select>
                  `}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloApiKeys_permissionsLabel", "Permissions")}
            description=${localizeTerm(
              this,
              "merchelloApiKeys_permissionsDescription",
              "Select the minimum Merchello RBAC scopes required. Refund execution is restricted to human Backoffice users.",
            )}
            mandatory>
            <div slot="editor">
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
        </div>

        <div slot="actions">
          <uui-button look="secondary" label=${cancelLabel} @click=${this._handleCancel}>
            ${cancelLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            ?disabled=${this._isSaving}
            state=${this._isSaving ? "waiting" : undefined}
            label=${saveLabel}
            @click=${this._handleSave}>
            ${saveLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 0;
        min-width: 0;
        width: 100%;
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
