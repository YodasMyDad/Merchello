import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { DiscountValueType } from "@orders/types/order.types.js";
import type { AddDiscountModalData, AddDiscountModalValue } from "@orders/modals/add-discount-modal.token.js";
import { DiscountMethod, DiscountStatus, type DiscountListItemDto } from "@discounts/types/discount.types.js";
import { formatCurrency, getCurrencyStep } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getCurrencySymbol } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getCurrentUserPermissions } from "@permissions/services/permissions.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

type OrderDiscountMode = "manual" | "code";

@customElement("merchello-add-discount-modal")
export class MerchelloAddDiscountModalElement extends UmbModalBaseElement<
  AddDiscountModalData,
  AddDiscountModalValue
> {
  @state() private _discountType: DiscountValueType = DiscountValueType.FixedAmount;
  @state() private _discountValue: number = 0;
  @state() private _discountValueInput: string = "";
  @state() private _discountDisplayName: string = "";
  @state() private _discountReason: string = "";
  @state() private _isVisibleToCustomer: boolean = false;
  @state() private _errors: Record<string, string> = {};

  @state() private _orderDiscountMode: OrderDiscountMode = "manual";
  @state() private _discountCode: string = "";
  @state() private _selectedCodeDiscountId: string = "";
  @state() private _availableCodeDiscounts: DiscountListItemDto[] = [];
  @state() private _isLoadingCodeDiscounts: boolean = false;
  @state() private _codeDiscountsError: string | null = null;

  // Discount preview state (from backend calculation)
  @state() private _discountPreview: { discountAmount: number } | null = null;
  @state() private _isLoadingPreview: boolean = false;
  @state() private _previewError: string | null = null;
  private _previewDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #previewRequestId = 0;
  #permissions = new MerchelloPermissionsController(this);

  override connectedCallback(): void {
    super.connectedCallback();

    if (this.data?.isOrderDiscount && !this.data?.existingDiscount) {
      this._orderDiscountMode = "code";
      void this._maybeLoadAvailableCodeDiscounts();
    }

    // Pre-fill with existing discount if editing
    if (this.data?.existingDiscount) {
      this._orderDiscountMode = "manual";
      this._discountType = this.data.existingDiscount.type;
      this._discountValue = this.data.existingDiscount.value;
      this._discountValueInput = this.data.existingDiscount.value > 0
        ? String(this.data.existingDiscount.value)
        : "";
      this._discountDisplayName = this.data.existingDiscount.displayName ?? this.data.existingDiscount.reason ?? "";
      this._discountReason = this.data.existingDiscount.reason ?? "";
      this._isVisibleToCustomer = this.data.existingDiscount.isVisibleToCustomer;
      this._refreshDiscountPreview();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#previewRequestId++;
    if (this._previewDebounceTimer) {
      clearTimeout(this._previewDebounceTimer);
      this._previewDebounceTimer = null;
    }
  }

  private async _maybeLoadAvailableCodeDiscounts(): Promise<void> {
    await getCurrentUserPermissions();
    if (!this.isConnected) return;
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.discountsRead)) {
      this._availableCodeDiscounts = [];
      this._codeDiscountsError = null;
      return;
    }
    await this._loadAvailableCodeDiscounts();
  }

  private async _loadAvailableCodeDiscounts(): Promise<void> {
    this._isLoadingCodeDiscounts = true;
    this._codeDiscountsError = null;
    const { data, error } = await MerchelloApi.getDiscounts({
      page: 1,
      pageSize: 200,
      status: DiscountStatus.Active,
      method: DiscountMethod.Code,
    });
    if (!this.isConnected) return;
    this._isLoadingCodeDiscounts = false;

    if (error || !data) {
      this._availableCodeDiscounts = [];
      this._codeDiscountsError =
        error?.message ??
        localizeTerm(this, "merchelloOrders_failedToLoadActiveDiscounts", "Failed to load active discount codes.");
      return;
    }

    this._availableCodeDiscounts = data.items.filter((discount) => !!discount.code);
  }

  /**
   * UX validation only.
   * Business rule validation remains in backend.
   */
  private _validate(): boolean {
    const errors: Record<string, string> = {};
    const isOrderDiscount = this.data?.isOrderDiscount ?? true;
    const isEditing = !!this.data?.existingDiscount;
    const useCodeMode = isOrderDiscount && this._orderDiscountMode === "code" && !isEditing;

    if (useCodeMode) {
      if (!this._discountCode.trim()) {
        errors.code = localizeTerm(
          this,
          "merchelloOrders_enterOrSelectDiscountCodeError",
          "Please enter or select a discount code",
        );
      }
      this._errors = errors;
      return Object.keys(errors).length === 0;
    }

    if (this._discountType !== DiscountValueType.Free) {
      if (!Number.isFinite(this._discountValue) || this._discountValue <= 0) {
        errors.value = localizeTerm(
          this,
          "merchelloOrders_discountValueGreaterThanZeroError",
          "Please enter a discount value greater than 0",
        );
      } else if (this._discountType === DiscountValueType.Percentage && this._discountValue > 100) {
        errors.value = localizeTerm(
          this,
          "merchelloOrders_percentageMaxError",
          "Percentage discount cannot exceed 100%",
        );
      }
    }

    if (!this._discountDisplayName.trim()) {
      errors.displayName = localizeTerm(
        this,
        "merchelloOrders_enterDisplayNameError",
        "Please enter a display name",
      );
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    this._handleApply();
  }

  private _handleApply(): void {
    if (!this._validate()) return;

    const isOrderDiscount = this.data?.isOrderDiscount ?? true;
    const isEditing = !!this.data?.existingDiscount;
    const useCodeMode = isOrderDiscount && this._orderDiscountMode === "code" && !isEditing;

    if (useCodeMode) {
      const trimmedCode = this._discountCode.trim();
      const selectedDiscount = this._availableCodeDiscounts.find(
        (d) =>
          d.id === this._selectedCodeDiscountId &&
          d.code?.trim().toLowerCase() === trimmedCode.toLowerCase()
      );
      this.value = {
        discountCode: trimmedCode,
        discountName: selectedDiscount?.name ?? null,
      };
      this.modalContext?.submit();
      return;
    }

    this.value = {
      discount: {
        displayName: this._discountDisplayName.trim() || null,
        type: this._discountType,
        value: this._discountType === DiscountValueType.Free ? 100 : this._discountValue,
        reason: this._discountReason.trim() || null,
        isVisibleToCustomer: this._isVisibleToCustomer,
      },
    };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getDiscountTypeOptions(): Array<{ name: string; value: string; selected: boolean }> {
    const options = [
      {
        name: localizeTerm(this, "merchelloOrders_discountTypeFixedAmount", "Fixed amount"),
        value: DiscountValueType.FixedAmount,
        selected: this._discountType === DiscountValueType.FixedAmount,
      },
      {
        name: localizeTerm(this, "merchelloOrders_discountTypePercentage", "Percentage"),
        value: DiscountValueType.Percentage,
        selected: this._discountType === DiscountValueType.Percentage,
      },
    ];

    if (this._discountType === DiscountValueType.Free) {
      options.push({
        name: localizeTerm(this, "merchelloOrders_discountTypeFree", "Free (100% off)"),
        value: DiscountValueType.Free,
        selected: true,
      });
    }

    return options;
  }

  private _getCodeDiscountOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloOrders_selectActiveDiscountPlaceholder", "Select active discount..."),
        value: "",
        selected: this._selectedCodeDiscountId === "",
      },
      ...this._availableCodeDiscounts.map((discount) => {
        const codePart = discount.code ? ` (${discount.code})` : "";
        const valuePart = discount.formattedValue ? ` — ${discount.formattedValue}` : "";
        return {
          name: `${discount.name}${codePart}${valuePart}`,
          value: discount.id,
          selected: discount.id === this._selectedCodeDiscountId,
        };
      }),
    ];
  }

  /**
   * Get the calculated discount amount from backend preview.
   */
  private _getCalculatedDiscount(): number | null {
    return this._discountPreview?.discountAmount ?? null;
  }

  /**
   * Refresh discount preview from backend with debouncing and stale-request protection.
   */
  private _refreshDiscountPreview(): void {
    if (this._previewDebounceTimer) {
      clearTimeout(this._previewDebounceTimer);
      this._previewDebounceTimer = null;
    }

    const requestId = ++this.#previewRequestId;
    const effectiveValue = this._discountType === DiscountValueType.Free ? 100 : this._discountValue;

    // Only call API for line item discounts (not order discounts)
    if (!this.data || this.data.isOrderDiscount || !Number.isFinite(effectiveValue) || effectiveValue <= 0) {
      this._discountPreview = null;
      this._previewError = null;
      this._isLoadingPreview = false;
      return;
    }

    this._previewError = null;
    this._previewDebounceTimer = setTimeout(async () => {
      if (!this.isConnected || requestId !== this.#previewRequestId) return;
      this._isLoadingPreview = true;
      this._previewError = null;
      try {
        const { data, error } = await MerchelloApi.previewDiscount({
          lineItemPrice: this.data!.lineItemPrice ?? 0,
          quantity: this.data!.lineItemQuantity ?? 1,
          discountType: this._discountType,
          discountValue: effectiveValue,
          currencyCode: this.data!.currencyCode,
        });

        if (!this.isConnected || requestId !== this.#previewRequestId) return;

        if (error) {
          this._discountPreview = null;
          this._previewError =
            error.message ||
            localizeTerm(this, "merchelloOrders_unableToCalculatePreview", "Unable to calculate preview");
        } else if (data) {
          this._discountPreview = {
            discountAmount: data.discountAmount,
          };
          this._previewError = null;
        }
      } catch {
        if (!this.isConnected || requestId !== this.#previewRequestId) return;
        this._discountPreview = null;
        this._previewError = localizeTerm(
          this,
          "merchelloOrders_unableToCalculatePreview",
          "Unable to calculate preview",
        );
      } finally {
        if (this.isConnected && requestId === this.#previewRequestId) {
          this._isLoadingPreview = false;
        }
      }
    }, 300);
  }

  private _handleDiscountTypeChange(e: Event): void {
    this._discountType = (e.target as HTMLSelectElement).value as DiscountValueType;
    if (this._errors.value) {
      const { value: _, ...rest } = this._errors;
      this._errors = rest;
    }
    this._refreshDiscountPreview();
  }

  private _handleDiscountValueChange(e: Event): void {
    const raw = (e.target as HTMLInputElement).value;
    this._discountValueInput = raw;
    const parsed = raw.trim() === "" ? 0 : Number(raw);
    this._discountValue = Number.isFinite(parsed) ? parsed : 0;
    if (this._errors.value) {
      const { value: _, ...rest } = this._errors;
      this._errors = rest;
    }
    this._refreshDiscountPreview();
  }

  private _handleCodeDiscountSelectionChange(e: Event): void {
    const selectedId = (e.target as HTMLSelectElement).value;
    this._selectedCodeDiscountId = selectedId;
    if (!selectedId) {
      this._discountCode = "";
      return;
    }
    const selected = this._availableCodeDiscounts.find((discount) => discount.id === selectedId);
    if (selected?.code) {
      this._discountCode = selected.code;
      const { code: _, ...rest } = this._errors;
      this._errors = rest;
    }
  }

  private _handleDiscountCodeInput(e: Event): void {
    const code = (e.target as HTMLInputElement).value;
    this._discountCode = code;
    const matching = this._availableCodeDiscounts.find(
      (discount) => discount.code?.trim().toLowerCase() === code.trim().toLowerCase()
    );
    this._selectedCodeDiscountId = matching?.id ?? "";
    if (this._errors.code) {
      const { code: _, ...rest } = this._errors;
      this._errors = rest;
    }
  }

  private _handleDisplayNameInput(e: Event): void {
    this._discountDisplayName = (e.target as HTMLInputElement).value;
    if (this._errors.displayName) {
      const { displayName: _, ...rest } = this._errors;
      this._errors = rest;
    }
  }

  private _switchOrderDiscountMode(mode: OrderDiscountMode): void {
    this._orderDiscountMode = mode;
    this._errors = {};
  }

  override render() {
    const currencyCode = this.data?.currencyCode ?? getCurrencyCode();
    const currencySymbol = this.data?.currencySymbol ?? getCurrencySymbol();
    const isOrderDiscount = this.data?.isOrderDiscount ?? true;
    const isEditing = !!this.data?.existingDiscount;
    const useCodeMode = isOrderDiscount && this._orderDiscountMode === "code" && !isEditing;
    const headline = isEditing
      ? localizeTerm(this, "merchelloOrders_editDiscountHeadline", "Edit discount")
      : isOrderDiscount
        ? localizeTerm(this, "merchelloOrders_addOrderDiscountHeadline", "Add order discount")
        : localizeTerm(this, "merchelloOrders_addLineItemDiscountHeadline", "Add line item discount");
    const showLinePreview = !isOrderDiscount && (this._discountType === DiscountValueType.Free || this._discountValue > 0);
    const applyCodeLabel = localizeTerm(this, "merchelloOrders_applyCode", "Apply code");
    const manualDiscountLabel = localizeTerm(this, "merchelloOrders_manualDiscount", "Manual discount");
    const chooseActiveDiscountLabel = localizeTerm(this, "merchelloOrders_chooseActiveDiscount", "Choose active discount");
    const discountTypeLabel = localizeTerm(this, "merchelloOrders_discountType", "Discount type");
    const displayNameLabel = localizeTerm(this, "merchelloOrders_displayName", "Display name");
    const reasonForDiscountLabel = localizeTerm(this, "merchelloOrders_reasonForDiscount", "Reason for discount");
    const visibleToCustomerLabel = localizeTerm(this, "merchelloOrders_visibleToCustomer", "Visible to customer");
    const calculatingLabel = localizeTerm(this, "merchelloOrders_calculating", "Calculating...");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const submitLabel = isEditing
      ? localizeTerm(this, "merchelloCommon_update", "Update")
      : useCodeMode
        ? applyCodeLabel
        : localizeTerm(this, "merchelloOrders_applyDiscount", "Apply discount");

    return html`
      <umb-body-layout headline=${headline}>
        <uui-form>
          <form id="discount-form" @submit=${this._handleSubmit}>
            <div id="main">
              ${!isOrderDiscount && this.data?.lineItemName ? html`
                <div class="context-info">
                  <span class="label">${localizeTerm(this, "merchelloOrders_applyingDiscountTo", "Applying discount to:")}</span>
                  <span class="item-name">${this.data.lineItemName}</span>
                  ${this.data.lineItemPrice !== undefined ? html`
                    <span class="item-price">
                      ${formatCurrency(this.data.lineItemPrice, currencyCode, currencySymbol)} x ${this.data.lineItemQuantity ?? 1}
                    </span>
                  ` : nothing}
                </div>
              ` : nothing}

              ${isOrderDiscount && !isEditing ? html`
                <uui-tab-group class="mode-tabs">
                  <uui-tab
                    label=${applyCodeLabel}
                    ?active=${this._orderDiscountMode === "code"}
                    @click=${() => this._switchOrderDiscountMode("code")}
                  >
                    ${applyCodeLabel}
                  </uui-tab>
                  <uui-tab
                    label=${manualDiscountLabel}
                    ?active=${this._orderDiscountMode === "manual"}
                    @click=${() => this._switchOrderDiscountMode("manual")}
                  >
                    ${manualDiscountLabel}
                  </uui-tab>
                </uui-tab-group>
              ` : nothing}

              ${useCodeMode ? html`
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.discountsRead) ? html`
                  <div class="form-row">
                    <label for="existing-discount">${chooseActiveDiscountLabel}</label>
                    ${this._isLoadingCodeDiscounts ? html`
                      <div class="loading-inline">
                        <uui-loader-circle></uui-loader-circle>
                        <span>${localizeTerm(this, "merchelloOrders_loadingDiscounts", "Loading discounts...")}</span>
                      </div>
                    ` : html`
                      <uui-select
                        id="existing-discount"
                        label=${chooseActiveDiscountLabel}
                        .options=${this._getCodeDiscountOptions()}
                        @change=${this._handleCodeDiscountSelectionChange}
                      ></uui-select>
                      ${this._codeDiscountsError ? html`<span class="error" role="alert">${this._codeDiscountsError}</span>` : nothing}
                    `}
                  </div>
                ` : nothing}

                <div class="form-row">
                  <label for="discount-code">${localizeTerm(this, "merchelloOrders_orEnterDiscountCode", "Or enter discount code")}</label>
                  <uui-input
                    id="discount-code"
                    label=${localizeTerm(this, "merchelloOrders_discountCode", "Discount code")}
                    .value=${this._discountCode}
                    @input=${this._handleDiscountCodeInput}
                    placeholder=${localizeTerm(this, "merchelloOrders_discountCodePlaceholder", "e.g. SAVE10")}
                  ></uui-input>
                  ${this._errors.code ? html`<span class="error" role="alert">${this._errors.code}</span>` : nothing}
                  <span class="helper">
                    ${localizeTerm(
                      this,
                      "merchelloOrders_discountCodeHelper",
                      "Uses the same discount validation and calculation path as checkout.",
                    )}
                  </span>
                </div>
              ` : html`
                <div class="form-row">
                  <label for="discount-type">${discountTypeLabel}</label>
                  <uui-select
                    id="discount-type"
                    label=${discountTypeLabel}
                    .options=${this._getDiscountTypeOptions()}
                    @change=${this._handleDiscountTypeChange}
                  ></uui-select>
                </div>

                ${this._discountType !== DiscountValueType.Free ? html`
                  <div class="form-row">
                    <label for="discount-value">
                      ${this._discountType === DiscountValueType.Percentage
                        ? localizeTerm(this, "merchelloOrders_valuePercentLabel", "Value (%)")
                        : !isOrderDiscount
                          ? localizeTerm(this, "merchelloOrders_valueCurrencyPerUnitLabel", "Value (%0%, per unit)", currencyCode)
                          : localizeTerm(this, "merchelloOrders_valueCurrencyLabel", "Value (%0%)", currencyCode)}
                    </label>
                    <div class="input-with-affix">
                      ${this._discountType === DiscountValueType.FixedAmount
                        ? html`<span class="prefix">${currencySymbol}</span>`
                        : nothing}
                      <uui-input
                        id="discount-value"
                        label=${localizeTerm(this, "merchelloOrders_discountValueAriaLabel", "Discount value")}
                        type="number"
                        .value=${this._discountValueInput}
                        @input=${this._handleDiscountValueChange}
                        min="0"
                        max=${this._discountType === DiscountValueType.Percentage ? "100" : ""}
                        step=${this._discountType === DiscountValueType.FixedAmount
                          ? getCurrencyStep(currencyCode)
                          : "0.01"}
                      ></uui-input>
                      ${this._discountType === DiscountValueType.Percentage
                        ? html`<span class="suffix">%</span>`
                        : nothing}
                    </div>
                    ${this._errors.value ? html`<span class="error" role="alert">${this._errors.value}</span>` : nothing}
                  </div>
                ` : nothing}

                <div class="form-row">
                  <label for="discount-display-name">${displayNameLabel}</label>
                  <uui-input
                    id="discount-display-name"
                    label=${displayNameLabel}
                    .value=${this._discountDisplayName}
                    @input=${this._handleDisplayNameInput}
                    placeholder=${localizeTerm(this, "merchelloOrders_displayNamePlaceholder", "Shown in order summaries")}
                  ></uui-input>
                  ${this._errors.displayName ? html`<span class="error" role="alert">${this._errors.displayName}</span>` : nothing}
                </div>

                <div class="form-row">
                  <label for="discount-reason">${reasonForDiscountLabel}</label>
                  <uui-input
                    id="discount-reason"
                    label=${reasonForDiscountLabel}
                    .value=${this._discountReason}
                    @input=${(e: Event) => (this._discountReason = (e.target as HTMLInputElement).value)}
                    placeholder=${localizeTerm(this, "merchelloCommon_optional", "Optional")}
                  ></uui-input>
                </div>

                <div class="form-row checkbox-row">
                  <uui-checkbox
                    label=${visibleToCustomerLabel}
                    .checked=${this._isVisibleToCustomer}
                    @change=${(e: Event) => (this._isVisibleToCustomer = (e.target as HTMLInputElement).checked)}
                  >
                    ${visibleToCustomerLabel}
                  </uui-checkbox>
                </div>
              `}

              ${showLinePreview ? html`
                <div class="summary ${this._isLoadingPreview ? "loading" : ""}">
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloCommon_discount", "Discount")}</span>
                    <span class="discount-amount">
                      ${this._isLoadingPreview
                        ? html`<span class="calculating">${calculatingLabel}</span>`
                        : this._previewError
                          ? html`<span class="error" role="alert">${this._previewError}</span>`
                          : this._getCalculatedDiscount() !== null
                            ? html`-${formatCurrency(this._getCalculatedDiscount()!, currencyCode, currencySymbol)}`
                            : html`<span class="calculating">${calculatingLabel}</span>`}
                    </span>
                  </div>
                </div>
              ` : nothing}
            </div>
          </form>
        </uui-form>

        <div slot="actions">
          <uui-button label=${cancelLabel} look="secondary" @click=${this._handleCancel}>
            ${cancelLabel}
          </uui-button>
          <uui-button
            type="submit"
            form="discount-form"
            label=${submitLabel}
            look="primary"
            color="positive"
          >
            ${submitLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    .mode-tabs {
      display: flex;
      width: 100%;
      --uui-tab-group-background: transparent;
      --uui-tab-background: transparent;
      --uui-tab-text-transform: none;
    }

    .context-info {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .context-info .label {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .context-info .item-name {
      font-weight: 500;
    }

    .context-info .item-price {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .checkbox-row {
      flex-direction: row;
      align-items: center;
    }

    label {
      font-weight: 500;
      font-size: 0.875rem;
    }

    uui-select {
      width: 100%;
    }

    .input-with-affix {
      display: flex;
      align-items: center;
    }

    .input-with-affix .prefix,
    .input-with-affix .suffix {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      padding: 0 var(--uui-size-space-3);
      height: 36px;
      display: flex;
      align-items: center;
      color: var(--uui-color-text-alt);
    }

    .input-with-affix .prefix {
      border-inline-end: none;
      border-radius: var(--uui-border-radius) 0 0 var(--uui-border-radius);
    }

    .input-with-affix .suffix {
      border-inline-start: none;
      border-radius: 0 var(--uui-border-radius) var(--uui-border-radius) 0;
    }

    .input-with-affix uui-input {
      flex: 1;
    }

    .summary {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
    }

    .summary.loading {
      opacity: 0.6;
    }

    .summary-row {
      display: flex;
      justify-content: space-between;
      font-size: 0.875rem;
    }

    .discount-amount {
      font-weight: 600;
      color: var(--uui-color-positive);
    }

    .calculating {
      font-style: italic;
      color: var(--uui-color-text-alt);
      font-weight: normal;
    }

    .loading-inline {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      min-height: 36px;
    }

    .helper {
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
    }

    .error {
      color: var(--uui-color-danger);
      font-size: 0.75rem;
    }
  `,
  ];
}

export default MerchelloAddDiscountModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-add-discount-modal": MerchelloAddDiscountModalElement;
  }
}
