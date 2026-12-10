import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import { getStoreSettings } from "@api/store-settings.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  MERCHELLO_PERMISSIONS,
  MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
  MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
} from "@permissions/constants.js";
import {
  formatRefundCapVerb,
  parseRefundCapVerbs,
} from "@permissions/data/from-server.management-api.mapping.js";
import type { MerchelloRefundCapUserPermissionModel } from "@permissions/types/permissions.types.js";

@customElement("merchello-input-refund-cap-permission")
export class MerchelloInputRefundCapPermissionElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  public get permissions(): MerchelloRefundCapUserPermissionModel[] {
    return this._permissions;
  }
  public set permissions(value: MerchelloRefundCapUserPermissionModel[] | undefined) {
    const normalized = Array.isArray(value) ? value : [];
    const oldValue = this._permissions;
    this._permissions = normalized;
    this._syncFromPermissions(normalized);
    this.requestUpdate("permissions", oldValue);
  }

  @property({ attribute: false })
  public fallbackPermissions?: string[];

  @property({ attribute: false })
  public manifest?: unknown;

  @state() private _isCapped = false;
  @state() private _maxRefundAmountInput = "100";
  @state() private _enforcePerInvoiceCumulative = true;
  @state() private _currencyCode = "USD";
  @state() private _currencySymbol = "$";
  @state() private _validationError: string | null = null;

  private _permissions: MerchelloRefundCapUserPermissionModel[] = [];
  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadStoreCurrency();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadStoreCurrency(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._currencyCode = settings.currencyCode || "USD";
    this._currencySymbol = settings.currencySymbol || "$";
  }

  private get _hasRefundVerbEnabled(): boolean {
    if (!this.fallbackPermissions) {
      return true;
    }

    return this.fallbackPermissions.some(
      (verb) => verb.toLowerCase() === MERCHELLO_PERMISSIONS.paymentsRefund.toLowerCase(),
    );
  }

  private _syncFromPermissions(items: MerchelloRefundCapUserPermissionModel[]): void {
    if (items.length === 0) {
      this._isCapped = false;
      this._validationError = null;
      return;
    }

    const first = items[0];
    const parsedFromVerbs = parseRefundCapVerbs(first.verbs);
    const isUnlimited =
      typeof first.isUnlimited === "boolean" ? first.isUnlimited : parsedFromVerbs.isUnlimited;

    if (isUnlimited) {
      this._isCapped = false;
      this._validationError = null;
      return;
    }

    const amount = first.maxRefundAmount ?? parsedFromVerbs.maxRefundAmount;
    const enforcePerInvoice =
      typeof first.enforcePerInvoiceCumulative === "boolean"
        ? first.enforcePerInvoiceCumulative
        : parsedFromVerbs.enforcePerInvoiceCumulative;

    this._isCapped = true;
    this._maxRefundAmountInput = amount !== null && amount !== undefined ? String(amount) : "0";
    this._enforcePerInvoiceCumulative = enforcePerInvoice;
    this._validationError = null;
  }

  private _emitPermissionsChange(): void {
    if (!this._isCapped) {
      this._permissions = [];
      this._validationError = null;
      this.dispatchEvent(new UmbChangeEvent());
      return;
    }

    const trimmed = this._maxRefundAmountInput.trim();
    const parsed = trimmed === "" ? Number.NaN : Number(trimmed);
    if (!Number.isFinite(parsed) || parsed < 0) {
      this._validationError = localizeTerm(
        this,
        "merchelloSettings_refundCapValidationNegative",
        "Enter a non-negative refund limit in store currency.",
      );
      return;
    }

    this._validationError = null;
    const verb = formatRefundCapVerb(false, parsed, this._enforcePerInvoiceCumulative);
    this._permissions = [
      {
        $type: MERCHELLO_REFUND_CAP_SCHEMA_TYPE,
        permissionType: MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
        userPermissionType: MERCHELLO_REFUND_CAP_USER_PERMISSION_TYPE,
        isUnlimited: false,
        maxRefundAmount: parsed,
        enforcePerInvoiceCumulative: this._enforcePerInvoiceCumulative,
        verbs: [verb],
      },
    ];
    this.dispatchEvent(new UmbChangeEvent());
  }

  private _handleToggleCapped(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    this._isCapped = checked;
    if (checked && !this._maxRefundAmountInput.trim()) {
      this._maxRefundAmountInput = "100";
    }
    this._emitPermissionsChange();
  }

  private _handleAmountInput(e: Event): void {
    this._maxRefundAmountInput = (e.target as HTMLInputElement).value;
    this._emitPermissionsChange();
  }

  private _handleCumulativeToggle(e: Event): void {
    this._enforcePerInvoiceCumulative = (e.target as HTMLInputElement).checked;
    this._emitPermissionsChange();
  }

  override render() {
    const step = getCurrencyStep(this._currencyCode);
    const limitToggleLabel = localizeTerm(
      this,
      "merchelloSettings_refundCapLimitToggleLabel",
      "Limit maximum refund amount",
    );
    const cumulativeLabel = localizeTerm(
      this,
      "merchelloSettings_refundCapCumulativeLabel",
      "Enforce limit cumulatively per invoice",
    );

    return html`
      <div class="refund-cap-editor">
        ${!this._hasRefundVerbEnabled
          ? html`
              <div class="info-notice" role="status">
                <uui-icon name="icon-info"></uui-icon>
                <span>
                  ${localizeTerm(this, "merchelloSettings_refundCapGrantNoticePrefix", "Grant")}
                  <strong>${localizeTerm(this, "merchelloPermissions_paymentsRefundLabel", "Process Refunds")}</strong>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_refundCapGrantNoticeSuffix",
                    "in the Merchello permissions section above for this cap to take effect.",
                  )}
                </span>
              </div>
            `
          : nothing}

        <div class="toggle-row">
          <uui-toggle
            id="limit-refund-toggle"
            label=${limitToggleLabel}
            .checked=${this._isCapped}
            @change=${this._handleToggleCapped}>
            ${limitToggleLabel}
          </uui-toggle>
          <p class="hint">
            ${localizeTerm(
              this,
              "merchelloSettings_refundCapLimitToggleHint",
              "When disabled, members of this group with Process Refunds can refund any refundable amount.",
            )}
          </p>
        </div>

        ${this._isCapped
          ? html`
              <div class="cap-fields">
                <uui-form-layout-item>
                  <uui-label slot="label" for="refund-cap-amount" required>
                    ${localizeTerm(
                      this,
                      "merchelloSettings_refundCapMaxAmountLabel",
                      "Maximum refund amount (%0%)",
                      this._currencyCode,
                    )}
                  </uui-label>
                  <uui-input
                    id="refund-cap-amount"
                    type="number"
                    min="0"
                    step=${step}
                    .value=${this._maxRefundAmountInput}
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_refundCapMaxAmountAria",
                      "Maximum refund amount in store currency",
                    )}
                    @input=${this._handleAmountInput}>
                    ${this._currencySymbol
                      ? html`<span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>`
                      : nothing}
                  </uui-input>
                  <div slot="description">
                    ${this._validationError
                      ? html`<span class="field-error" role="alert">${this._validationError}</span>`
                      : html`<span class="hint">${localizeTerm(
                          this,
                          "merchelloSettings_refundCapMaxAmountHint",
                          "Evaluated in canonical store currency (%0%) across all presentment currencies.",
                          this._currencyCode,
                        )}</span>`}
                  </div>
                </uui-form-layout-item>

                <div class="cumulative-field">
                  <uui-checkbox
                    id="refund-cap-cumulative"
                    label=${cumulativeLabel}
                    .checked=${this._enforcePerInvoiceCumulative}
                    @change=${this._handleCumulativeToggle}>
                    ${cumulativeLabel}
                  </uui-checkbox>
                  <p class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_refundCapCumulativeHint",
                      "Prevents splitting a large refund into multiple smaller refunds on the same invoice to bypass the limit.",
                    )}
                  </p>
                </div>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .refund-cap-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .info-notice {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      font-size: var(--uui-type-small-size);
    }

    .info-notice uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .toggle-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .cap-fields {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .currency-prefix {
      padding: 0 var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
    }

    .cumulative-field {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .hint {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .field-error {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    uui-input {
      width: 100%;
      max-width: 280px;
    }
  `;
}

export default MerchelloInputRefundCapPermissionElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-input-refund-cap-permission": MerchelloInputRefundCapPermissionElement;
  }
}
