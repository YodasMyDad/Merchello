import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { CustomerAddressDto } from "@customers/types/customer.types.js";
import { MarketingOptInLevel } from "@customers/types/customer.types.js";
import type { SubscriptionListItemDto } from "@subscriptions/types/subscription.types.js";
import { normalizeSubscriptionStatus } from "@subscriptions/types/subscription.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type { CustomerEditModalData, CustomerEditModalValue } from "@customers/modals/customer-edit-modal.token.js";
import { MERCHELLO_CUSTOMER_DSAR_MODAL } from "@customers/modals/customer-dsar-modal.token.js";
import { MERCHELLO_CUSTOMER_ERASE_MODAL } from "@customers/modals/customer-erase-modal.token.js";
import { MERCHELLO_CUSTOMER_MERGE_MODAL } from "@customers/modals/customer-merge-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { formatDateTime, getCurrencyStep } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import "@umbraco-cms/backoffice/member";
import "@shared/components/tag-input.element.js";
import "@shared/components/actions-dropdown.element.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

const CUSTOMER_EDIT_FORM_ID = "MerchelloCustomerEditForm";

@customElement("merchello-customer-edit-modal")
export class MerchelloCustomerEditModalElement extends UmbModalBaseElement<
  CustomerEditModalData,
  CustomerEditModalValue
> {
  @state() private _email = "";
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _phone = "";
  @state() private _notes = "";
  @state() private _taxExempt = false;
  @state() private _taxExemptionNumber = "";
  @state() private _originalTaxExemptionNumber = "";
  @state() private _addresses: CustomerAddressDto[] = [];
  @state() private _isLoadingAddresses = false;
  @state() private _subscriptions: SubscriptionListItemDto[] = [];
  @state() private _isLoadingSubscriptions = false;
  @state() private _memberKey = "";
  @state() private _originalMemberKey = "";
  @state() private _tags: string[] = [];
  @state() private _allTags: string[] = [];
  @state() private _isFlagged = false;
  @state() private _acceptsMarketing = false;
  @state() private _hasAccountTerms = false;
  @state() private _paymentTermsDays = "";
  @state() private _originalPaymentTermsDays = "";
  @state() private _creditLimit = "";
  @state() private _originalCreditLimit = "";
  @state() private _isSaving = false;
  @state() private _isDeleting = false;
  @state() private _errors: Record<string, string> = {};
  @state() private _canWriteCustomers = false;
  @state() private _canExportCustomers = false;
  @state() private _canEraseCustomers = false;

  #modalManager?: UmbModalManagerContext;
  #isConnected = false;
  #unsubscribePermissions?: () => void;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  private get _isEditMode(): boolean {
    return Boolean(this.data?.customer?.id);
  }

  private get _isAnonymized(): boolean {
    return Boolean(this.data?.customer?.isAnonymized);
  }

  private get _isReadOnly(): boolean {
    return this._isAnonymized || !this._canWriteCustomers;
  }

  private _syncPermissions(): void {
    this._canWriteCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersWrite);
    this._canExportCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersExport);
    this._canEraseCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersErase);
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._syncPermissions();
    this.#unsubscribePermissions = subscribePermissions(() => {
      this._syncPermissions();
    });
    void getCurrentUserPermissions().then(() => {
      if (this.#isConnected) {
        this._syncPermissions();
      }
    });

    if (this.data?.customer) {
      this._email = this.data.customer.email ?? "";
      this._firstName = this.data.customer.firstName ?? "";
      this._lastName = this.data.customer.lastName ?? "";
      this._phone = this.data.customer.phone ?? "";
      this._notes = this.data.customer.notes ?? "";
      this._taxExempt = this.data.customer.taxExempt ?? false;
      this._taxExemptionNumber = this.data.customer.taxExemptionNumber ?? "";
      this._originalTaxExemptionNumber = this._taxExemptionNumber;
      this._memberKey = this.data.customer.memberKey ?? "";
      this._originalMemberKey = this.data.customer.memberKey ?? "";
      this._tags = this.data.customer.tags ?? [];
      this._isFlagged = this.data.customer.isFlagged ?? false;
      this._acceptsMarketing = this.data.customer.acceptsMarketing ?? false;
      this._hasAccountTerms = this.data.customer.hasAccountTerms ?? false;
      this._paymentTermsDays = this.data.customer.paymentTermsDays?.toString() ?? "";
      this._originalPaymentTermsDays = this._paymentTermsDays;
      this._creditLimit = this.data.customer.creditLimit?.toString() ?? "";
      this._originalCreditLimit = this._creditLimit;
    }

    this._loadAllTags();
    if (this._isEditMode) {
      this._loadAddresses();
      this._loadSubscriptions();
    }
  }

  protected override firstUpdated(): void {
    requestAnimationFrame(() => {
      if (!this._isReadOnly) {
        const emailInput = this.renderRoot.querySelector<HTMLElement>("#customer-email");
        emailInput?.focus();
      }
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
  }

  private async _loadAllTags(): Promise<void> {
    const { data } = await MerchelloApi.getAllCustomerTags();
    if (!this.#isConnected) return;
    this._allTags = data ?? [];
  }

  private async _loadAddresses(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId) return;
    this._isLoadingAddresses = true;
    const { data } = await MerchelloApi.getCustomerAddresses(customerId);
    if (!this.#isConnected) return;
    this._addresses = data ?? [];
    this._isLoadingAddresses = false;
  }

  private async _loadSubscriptions(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId) return;
    this._isLoadingSubscriptions = true;
    const { data } = await MerchelloApi.getSubscriptions({ customerId, page: 1, pageSize: 20 });
    if (!this.#isConnected) return;
    this._subscriptions = data?.items ?? [];
    this._isLoadingSubscriptions = false;
  }

  private _validateEmail(email: string): boolean {
    if (!email.trim()) return false;
    const emailRegex = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
    return emailRegex.test(email);
  }

  private _clearFieldError(field: string): void {
    if (!this._errors[field]) return;
    const { [field]: _fieldError, ...rest } = this._errors;
    this._errors = rest;
  }

  private _validateBusinessRules(): boolean {
    const errors: Record<string, string> = {};

    if (!this._validateEmail(this._email)) {
      errors.email = localizeTerm(this, "merchelloCustomers_validEmailRequired", "Enter a valid email address.");
    }

    if (this._hasAccountTerms && this._paymentTermsDays) {
      const terms = Number(this._paymentTermsDays);
      const isWholeNumber = /^\d+$/.test(this._paymentTermsDays);
      if (!isWholeNumber || !Number.isFinite(terms) || terms < 1 || terms > 365) {
        errors.paymentTermsDays = localizeTerm(
          this,
          "merchelloCustomers_paymentTermsValidation",
          "Payment terms must be a whole number from 1 to 365.",
        );
      }
    }

    if (this._hasAccountTerms && this._creditLimit) {
      const limit = Number(this._creditLimit);
      if (!Number.isFinite(limit) || limit < 0) {
        errors.creditLimit = localizeTerm(
          this,
          "merchelloCustomers_creditLimitValidation",
          "Credit limit must be zero or greater.",
        );
      }
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSave(): Promise<void> {
    if (this._isReadOnly) return;
    if (!this._validateBusinessRules()) return;

    this._isSaving = true;

    const customerId = this.data?.customer?.id;
    if (!customerId) {
      const paymentTermsDays = this._hasAccountTerms && this._paymentTermsDays
        ? Number.parseInt(this._paymentTermsDays, 10)
        : null;
      const creditLimit = this._hasAccountTerms && this._creditLimit
        ? Number.parseFloat(this._creditLimit)
        : null;
      const taxExemptionNumber = this._taxExempt && this._taxExemptionNumber.trim()
        ? this._taxExemptionNumber.trim()
        : null;

      const { data, error } = await MerchelloApi.createCustomer({
        email: this._email.trim(),
        firstName: this._firstName.trim() || null,
        lastName: this._lastName.trim() || null,
        phone: this._phone.trim() || null,
        notes: this._notes.trim() || null,
        taxExempt: this._taxExempt,
        taxExemptionNumber,
        memberKey: this._memberKey || null,
        tags: this._tags,
        isFlagged: this._isFlagged,
        acceptsMarketing: this._acceptsMarketing,
        hasAccountTerms: this._hasAccountTerms,
        paymentTermsDays,
        creditLimit,
      });

      this._isSaving = false;

      if (error) {
        this._errors = { general: error.message };
        return;
      }

      this.value = { customer: data, isCreated: true };
      this.modalContext?.submit();
      return;
    }

    const memberKeyChanged = this._memberKey !== this._originalMemberKey;
    const clearMemberKey = memberKeyChanged && !this._memberKey;

    const paymentTermsChanged = this._paymentTermsDays !== this._originalPaymentTermsDays;
    const clearPaymentTermsDays = (paymentTermsChanged && !this._paymentTermsDays) || !this._hasAccountTerms;
    const paymentTermsDays = this._hasAccountTerms && paymentTermsChanged && this._paymentTermsDays
      ? Number.parseInt(this._paymentTermsDays, 10)
      : undefined;

    const creditLimitChanged = this._creditLimit !== this._originalCreditLimit;
    const clearCreditLimit = (creditLimitChanged && !this._creditLimit) || !this._hasAccountTerms;
    const creditLimit = this._hasAccountTerms && creditLimitChanged && this._creditLimit
      ? Number.parseFloat(this._creditLimit)
      : undefined;

    const trimmedTaxExemptionNumber = this._taxExemptionNumber.trim();
    const taxExemptionNumberChanged = trimmedTaxExemptionNumber !== this._originalTaxExemptionNumber.trim();
    const clearTaxExemptionNumber = (taxExemptionNumberChanged && !trimmedTaxExemptionNumber) || !this._taxExempt;
    const taxExemptionNumber = this._taxExempt && taxExemptionNumberChanged && trimmedTaxExemptionNumber
      ? trimmedTaxExemptionNumber
      : undefined;

    const { data, error } = await MerchelloApi.updateCustomer(customerId, {
      email: this._email.trim(),
      firstName: this._firstName.trim() || null,
      lastName: this._lastName.trim() || null,
      phone: this._phone.trim() || null,
      notes: this._notes.trim() || null,
      taxExempt: this._taxExempt,
      taxExemptionNumber,
      clearTaxExemptionNumber,
      memberKey: memberKeyChanged && this._memberKey ? this._memberKey : undefined,
      clearMemberKey,
      tags: this._tags,
      isFlagged: this._isFlagged,
      acceptsMarketing: this._acceptsMarketing,
      hasAccountTerms: this._hasAccountTerms,
      paymentTermsDays,
      clearPaymentTermsDays,
      creditLimit,
      clearCreditLimit,
    });

    this._isSaving = false;

    if (error) {
      this._errors = { general: error.message };
      return;
    }

    this.value = { customer: data, isUpdated: true };
    this.modalContext?.submit();
  }

  private async _openDsarModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_DSAR_MODAL, {
      data: { customer },
    });
    await modal.onSubmit().catch(() => undefined);
  }

  private async _openMergeModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_MERGE_MODAL, {
      data: { sourceCustomer: customer },
    });
    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isMerged) {
      this.value = { customer: result.result?.targetCustomer, isMerged: true };
      this.modalContext?.submit();
    }
  }

  private async _openEraseModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_ERASE_MODAL, {
      data: { customer },
    });
    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isErased) {
      this.value = { isErased: true };
      this.modalContext?.submit();
    }
  }

  private async _handleDeleteCustomer(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager || this._isDeleting) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer"),
        content: localizeTerm(
          this,
          "merchelloCustomers_deleteCustomerConfirmMessage",
          "Permanently delete %0%? This revokes any saved payment methods and removes the customer record. Customers with orders or financial history cannot be hard-deleted and must use GDPR Anonymisation instead.",
          customer.email,
        ),
        confirmLabel: localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer"),
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;
    this._isDeleting = true;
    const { error } = await MerchelloApi.deleteCustomer(customer.id);
    if (!this.#isConnected) return;
    this._isDeleting = false;

    if (error) {
      this._errors = { general: error.message };
      return;
    }

    this.value = { isDeleted: true };
    this.modalContext?.submit();
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();

    const form = e.currentTarget as HTMLFormElement;
    if (!form.checkValidity()) {
      form.reportValidity();
      return;
    }

    await this._handleSave();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _handleMemberChange(e: Event): void {
    const target = e.target as HTMLElement & { value?: string };
    this._memberKey = target.value ?? "";
  }

  private _getAddressTypeLabel(addressTypeLabel: string | null | undefined, addressType?: number): string {
    const normalized = (addressTypeLabel ?? "").trim().toLowerCase();
    if (normalized === "billing" || (!normalized && addressType === 1)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeBilling", "Billing");
    }
    if (normalized === "shipping" || (!normalized && addressType === 2)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeShipping", "Shipping");
    }
    if (normalized === "both" || (!normalized && addressType === 3)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeBoth", "Billing & shipping");
    }
    return addressTypeLabel || localizeTerm(this, "merchelloCommon_address", "Address");
  }

  private _formatMarketingOptInLevel(level?: MarketingOptInLevel | number | string): string | null {
    if (level === undefined || level === null) return null;
    if (level === MarketingOptInLevel.SingleOptIn || level === "SingleOptIn") {
      return localizeTerm(this, "merchelloCustomers_marketingOptInSingle", "Single opt-in");
    }
    if (level === MarketingOptInLevel.ConfirmedOptIn || level === "ConfirmedOptIn") {
      return localizeTerm(this, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in");
    }
    if (level === MarketingOptInLevel.PendingConfirmation || level === "PendingConfirmation") {
      return localizeTerm(this, "merchelloCustomers_marketingOptInPending", "Pending confirmation");
    }
    return null;
  }

  private _renderMarketingAuditMetadata(): unknown {
    const customer = this.data?.customer;
    if (!customer) return nothing;

    const levelLabel = this._formatMarketingOptInLevel(customer.marketingOptInLevel);
    const source = customer.marketingConsentSource?.trim() || null;
    const updatedAt = customer.acceptsMarketingUpdatedAtUtc
      ? formatDateTime(customer.acceptsMarketingUpdatedAtUtc)
      : null;

    if (!levelLabel && !source && !updatedAt) {
      return nothing;
    }

    const parts: string[] = [];
    if (levelLabel) {
      parts.push(levelLabel);
    }
    if (source) {
      parts.push(`${localizeTerm(this, "merchelloCustomers_marketingConsentSource", "Source")}: ${source}`);
    }
    if (updatedAt) {
      parts.push(`${localizeTerm(this, "merchelloCustomers_marketingConsentUpdated", "Updated")}: ${updatedAt}`);
    }

    return html`<div class="marketing-audit-meta">${parts.join(" · ")}</div>`;
  }

  private _renderDescription(field: string, fallbackText: string): unknown {
    if (this._errors[field]) {
      return html`<span class="field-error" role="alert">${this._errors[field]}</span>`;
    }

    return html`<span class="hint">${fallbackText}</span>`;
  }

  override render() {
    const customer = this.data?.customer;
    const isEdit = this._isEditMode;
    const isReadOnly = this._isReadOnly;
    const hasPrivacyActions =
      isEdit &&
      !this._isAnonymized &&
      (this._canExportCustomers || this._canWriteCustomers || this._canEraseCustomers);

    return html`
      <umb-body-layout>
        <div id="header" slot="header">
          <h3>
            ${isEdit
              ? isReadOnly
                ? localizeTerm(this, "merchelloCustomers_customerDetails", "Customer details")
                : localizeTerm(this, "merchelloCustomers_editCustomer", "Edit customer")
              : localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
          </h3>
          ${isEdit
            ? html`
                <merchello-actions-dropdown
                  category="customer"
                  .customerId=${customer?.id}
                ></merchello-actions-dropdown>
              `
            : nothing}
        </div>
        <div id="main">
          ${this._isAnonymized
            ? html`
                <div class="anonymized-banner" role="status">
                  <uui-icon name="icon-lock"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloCustomers_anonymisedReadOnlyTitle", "Customer PII anonymised (read-only)")}</strong>
                    <div>
                      ${customer?.dateAnonymizedUtc
                        ? localizeTerm(
                            this,
                            "merchelloCustomers_anonymisedReadOnlyWithDate",
                            "This customer was anonymised on %0%. Profile edits, merges, and further erasure are permanently disabled.",
                            formatDateTime(customer.dateAnonymizedUtc),
                          )
                        : localizeTerm(
                            this,
                            "merchelloCustomers_anonymisedReadOnlyWithoutDate",
                            "This customer was anonymised. Profile edits, merges, and further erasure are permanently disabled.",
                          )}
                    </div>
                  </div>
                </div>
              `
            : nothing}

          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}

          <uui-form>
            <form id=${CUSTOMER_EDIT_FORM_ID} @submit=${this._handleSubmit}>
              <uui-box headline=${localizeTerm(this, "merchelloCustomers_customerDetails", "Customer details")}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-email" required>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-label>
                  <uui-input
                    id="customer-email"
                    name="customer-email"
                    type="email"
                    maxlength="254"
                    required
                    ?readonly=${isReadOnly}
                    .value=${this._email}
                    @input=${(e: Event) => {
                      this._email = (e.target as HTMLInputElement).value;
                      this._clearFieldError("email");
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_emailPlaceholder", "customer@example.com")}
                    label=${localizeTerm(this, "merchelloCustomers_emailAddress", "Email address")}>
                  </uui-input>
                  <div slot="description">
                    ${this._renderDescription(
                      "email",
                      localizeTerm(
                        this,
                        "merchelloCustomers_emailDescription",
                        "Primary contact and identity for this customer record.",
                      ),
                    )}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-firstName">${localizeTerm(this, "merchelloCustomers_firstName", "First name")}</uui-label>
                  <uui-input
                    id="customer-firstName"
                    name="customer-firstName"
                    maxlength="200"
                    ?readonly=${isReadOnly}
                    .value=${this._firstName}
                    @input=${(e: Event) => {
                      this._firstName = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_firstNamePlaceholder", "Jane")}
                    label=${localizeTerm(this, "merchelloCustomers_firstName", "First name")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-lastName">${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}</uui-label>
                  <uui-input
                    id="customer-lastName"
                    name="customer-lastName"
                    maxlength="200"
                    ?readonly=${isReadOnly}
                    .value=${this._lastName}
                    @input=${(e: Event) => {
                      this._lastName = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_lastNamePlaceholder", "Smith")}
                    label=${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-phone">${localizeTerm(this, "merchelloCommon_phone", "Phone")}</uui-label>
                  <uui-input
                    id="customer-phone"
                    name="customer-phone"
                    type="tel"
                    maxlength="50"
                    ?readonly=${isReadOnly}
                    .value=${this._phone}
                    @input=${(e: Event) => {
                      this._phone = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_phonePlaceholder", "+44 7700 900123")}
                    label=${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-notes">${localizeTerm(this, "merchelloCommon_notes", "Notes")}</uui-label>
                  <uui-textarea
                    id="customer-notes"
                    name="customer-notes"
                    rows="3"
                    ?readonly=${isReadOnly}
                    .value=${this._notes}
                    @input=${(e: Event) => {
                      this._notes = (e.target as HTMLTextAreaElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_notesPlaceholder", "Internal merchant notes about this customer")}
                    label=${localizeTerm(this, "merchelloCustomers_customerNotes", "Customer notes")}>
                  </uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-tax-exempt">${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</uui-label>
                  <uui-toggle
                    id="customer-tax-exempt"
                    label=${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
                    ?disabled=${isReadOnly}
                    .checked=${this._taxExempt}
                    @change=${(e: Event) => {
                      this._taxExempt = (e.target as HTMLInputElement).checked;
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloCustomers_taxExemptDescription",
                      "Exempt this customer from tax calculation where supported.",
                    )}
                  </div>
                </uui-form-layout-item>

                ${this._taxExempt
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="customer-tax-exemption-number">
                          ${localizeTerm(this, "merchelloCustomers_taxExemptionNumber", "Tax exemption certificate / ID")}
                        </uui-label>
                        <uui-input
                          id="customer-tax-exemption-number"
                          name="customer-tax-exemption-number"
                          maxlength="100"
                          ?readonly=${isReadOnly}
                          .value=${this._taxExemptionNumber}
                          @input=${(e: Event) => {
                            this._taxExemptionNumber = (e.target as HTMLInputElement).value;
                          }}
                          placeholder=${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberPlaceholder",
                            "e.g., VAT-123456 or EXEMPT-2026",
                          )}
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberLabel",
                            "Tax exemption certificate or ID",
                          )}>
                        </uui-input>
                        <div slot="description" class="hint">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberDescription",
                            "Optional exemption certificate or resale ID passed to external tax providers and recorded on orders.",
                          )}
                        </div>
                      </uui-form-layout-item>
                    `
                  : nothing}

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloCustomers_linkedMember", "Linked member")}</uui-label>
                  <umb-input-member
                    max="1"
                    ?readonly=${isReadOnly}
                    .value=${this._memberKey}
                    @change=${this._handleMemberChange}>
                  </umb-input-member>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_linkedMemberDescription", "Link this customer to an Umbraco member account.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloCommon_tags", "Tags")}</uui-label>
                  <merchello-tag-input
                    ?disabled=${isReadOnly}
                    .tags=${this._tags}
                    .suggestions=${this._allTags}
                    placeholder=${localizeTerm(this, "merchelloCustomers_addTagPlaceholder", "Add tag")}
                    @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                      if (!isReadOnly) {
                        this._tags = e.detail.tags;
                      }
                    }}>
                  </merchello-tag-input>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_tagsDescription", "Used for segmentation and filtering.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-flagged">${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</uui-label>
                  <uui-toggle
                    id="customer-flagged"
                    label=${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}
                    ?disabled=${isReadOnly}
                    .checked=${this._isFlagged}
                    @change=${(e: Event) => {
                      this._isFlagged = (e.target as HTMLInputElement).checked;
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_flaggedCustomerDescription", "Use for customers that need manual review.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-marketing">${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</uui-label>
                  <uui-toggle
                    id="customer-marketing"
                    label=${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}
                    ?disabled=${isReadOnly}
                    .checked=${this._acceptsMarketing}
                    @change=${(e: Event) => {
                      this._acceptsMarketing = (e.target as HTMLInputElement).checked;
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_acceptsMarketingDescription", "Customer opted in to marketing messages.")}
                    ${this._renderMarketingAuditMetadata()}
                  </div>
                </uui-form-layout-item>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloCustomers_accountTerms", "Account terms")}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-account-terms">${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</uui-label>
                  <uui-toggle
                    id="customer-account-terms"
                    label=${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}
                    ?disabled=${isReadOnly}
                    .checked=${this._hasAccountTerms}
                    @change=${(e: Event) => {
                      this._hasAccountTerms = (e.target as HTMLInputElement).checked;
                      this._clearFieldError("paymentTermsDays");
                      this._clearFieldError("creditLimit");
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_allowAccountTermsDescription", "Allow this customer to order with payment terms.")}
                  </div>
                </uui-form-layout-item>

                ${this._hasAccountTerms
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="payment-terms">${localizeTerm(this, "merchelloCustomers_paymentTermsDays", "Payment terms (days)")}</uui-label>
                        <uui-input
                          id="payment-terms"
                          name="payment-terms"
                          type="number"
                          min="1"
                          max="365"
                          ?readonly=${isReadOnly}
                          .value=${this._paymentTermsDays}
                          @input=${(e: Event) => {
                            this._paymentTermsDays = (e.target as HTMLInputElement).value;
                            this._clearFieldError("paymentTermsDays");
                          }}
                          placeholder="30"
                          label=${localizeTerm(this, "merchelloCustomers_paymentTermsDaysLabel", "Payment terms in days")}>
                        </uui-input>
                        <div slot="description">
                          ${this._renderDescription(
                            "paymentTermsDays",
                            localizeTerm(
                              this,
                              "merchelloCustomers_paymentTermsDaysDescription",
                              "Example: 30 for net 30 or 60 for net 60.",
                            ),
                          )}
                        </div>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="credit-limit">
                          ${localizeTerm(this, "merchelloCustomers_creditLimitWithCurrency", "Credit limit (%0%)", getCurrencyCode())}
                        </uui-label>
                        <uui-input
                          id="credit-limit"
                          name="credit-limit"
                          type="number"
                          min="0"
                          step=${getCurrencyStep()}
                          ?readonly=${isReadOnly}
                          .value=${this._creditLimit}
                          @input=${(e: Event) => {
                            this._creditLimit = (e.target as HTMLInputElement).value;
                            this._clearFieldError("creditLimit");
                          }}
                          placeholder="5000.00"
                          label=${localizeTerm(this, "merchelloCustomers_creditLimit", "Credit limit")}>
                        </uui-input>
                        <div slot="description">
                          ${this._renderDescription(
                            "creditLimit",
                            localizeTerm(this, "merchelloCustomers_creditLimitDescription", "Optional. Leave blank for no limit."),
                          )}
                        </div>
                      </uui-form-layout-item>
                    `
                  : nothing}
              </uui-box>

              ${isEdit
                ? html`
                    <uui-box headline=${localizeTerm(this, "merchelloCustomers_savedAddresses", "Saved addresses")}>
                      ${this._isLoadingAddresses
                        ? html`<uui-loader></uui-loader>`
                        : this._addresses.length === 0
                          ? html`<p class="hint">${localizeTerm(this, "merchelloCustomers_noSavedAddresses", "No saved addresses recorded for this customer.")}</p>`
                          : html`
                              <div class="address-list">
                                ${this._addresses.map(
                                  (addr) => html`
                                    <div class="address-card">
                                      <div class="address-card-header">
                                        <strong>${addr.label || this._getAddressTypeLabel(addr.addressTypeLabel, addr.addressType)}</strong>
                                        ${addr.isDefault
                                          ? html`<uui-tag color="positive" look="primary">${localizeTerm(this, "merchelloCommon_default", "Default")}</uui-tag>`
                                          : nothing}
                                      </div>
                                      <div class="address-lines">
                                        ${addr.name ? html`<div>${addr.name}</div>` : nothing}
                                        ${addr.company ? html`<div>${addr.company}</div>` : nothing}
                                        ${addr.addressOne ? html`<div>${addr.addressOne}</div>` : nothing}
                                        ${addr.addressTwo ? html`<div>${addr.addressTwo}</div>` : nothing}
                                        <div>
                                          ${[addr.townCity, addr.regionCode || addr.countyState, addr.postalCode]
                                            .filter(Boolean)
                                            .join(", ")}
                                        </div>
                                        ${addr.countryCode || addr.country ? html`<div>${addr.countryCode || addr.country}</div>` : nothing}
                                        ${addr.phone ? html`<div class="hint">${addr.phone}</div>` : nothing}
                                      </div>
                                    </div>
                                  `
                                )}
                              </div>
                            `}
                    </uui-box>

                    <uui-box headline=${localizeTerm(this, "merchello_subscriptions", "Subscriptions")}>
                      ${this._isLoadingSubscriptions
                        ? html`<uui-loader></uui-loader>`
                        : this._subscriptions.length === 0
                          ? html`<p class="hint">${localizeTerm(this, "merchelloCustomers_noSubscriptions", "No subscriptions found for this customer.")}</p>`
                          : html`
                              <div class="address-list">
                                ${this._subscriptions.map((sub) => {
                                  const statusName = normalizeSubscriptionStatus(sub.status);
                                  return html`
                                    <div class="address-card">
                                      <div class="address-card-header">
                                        <strong>${sub.planName}</strong>
                                        <uui-tag
                                          color=${statusName === "Active" || statusName === "Trialing"
                                            ? "positive"
                                            : statusName === "Paused" || statusName === "PastDue"
                                              ? "warning"
                                              : "default"}
                                          look="secondary">
                                          ${localizeStatusLabel(this, sub.statusLabel || statusName)}
                                        </uui-tag>
                                      </div>
                                      <div class="address-lines">
                                        <div>${formatCurrency(sub.amount, sub.currencyCode)} × ${sub.quantity} (${sub.paymentProviderAlias})</div>
                                        ${sub.nextBillingDate
                                          ? html`
                                              <div class="hint">
                                                ${localizeTerm(
                                                  this,
                                                  "merchelloCustomers_nextBilling",
                                                  "Next billing: %0%",
                                                  formatDateTime(sub.nextBillingDate),
                                                )}
                                              </div>
                                            `
                                          : nothing}
                                      </div>
                                    </div>
                                  `;
                                })}
                              </div>
                            `}
                    </uui-box>
                  `
                : nothing}

              ${hasPrivacyActions
                ? html`
                    <uui-box headline=${localizeTerm(this, "merchelloCustomers_privacyAndLifecycle", "Privacy & lifecycle")}>
                      <p class="hint">
                        ${localizeTerm(
                          this,
                          "merchelloCustomers_privacyAndLifecycleDescription",
                          "Manage GDPR data subject requests, deduplicate duplicate customer records, or erase personal data while keeping statutory financial totals intact.",
                        )}
                      </p>
                      <div class="lifecycle-actions">
                        ${this._canExportCustomers
                          ? html`
                              <uui-button
                                look="secondary"
                                label=${localizeTerm(this, "merchelloCustomers_exportCustomerDataDsar", "Export customer data (DSAR)")}
                                @click=${this._openDsarModal}>
                                ${localizeTerm(this, "merchelloCustomers_exportDataDsar", "Export data (DSAR)")}
                              </uui-button>
                            `
                          : nothing}
                        ${this._canWriteCustomers
                          ? html`
                              <uui-button
                                look="secondary"
                                label=${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                                @click=${this._openMergeModal}>
                                ${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                              </uui-button>
                            `
                          : nothing}
                        ${this._canEraseCustomers
                          ? html`
                              <uui-button
                                look="secondary"
                                color="danger"
                                label=${localizeTerm(
                                  this,
                                  "merchelloCustomers_anonymiseOrEraseLabel",
                                  "Anonymise or erase customer PII (GDPR)",
                                )}
                                @click=${this._openEraseModal}>
                                ${localizeTerm(this, "merchelloCustomers_anonymiseErasePii", "Anonymise / Erase PII (GDPR)")}
                              </uui-button>
                            `
                          : nothing}
                        ${this._canEraseCustomers && (customer?.orderCount ?? 0) === 0
                          ? html`
                              <uui-button
                                look="outline"
                                color="danger"
                                label=${localizeTerm(this, "merchelloCustomers_permanentlyDeleteCustomer", "Permanently delete customer")}
                                ?disabled=${this._isDeleting}
                                @click=${this._handleDeleteCustomer}>
                                ${this._isDeleting
                                  ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                                  : localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer")}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                    </uui-box>
                  `
                : nothing}
            </form>
          </uui-form>
        </div>

        <uui-button
          slot="actions"
          label=${isReadOnly
            ? localizeTerm(this, "merchelloCommon_close", "Close")
            : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          look="secondary"
          ?disabled=${this._isSaving || this._isDeleting}
          @click=${this._handleCancel}>
          ${isReadOnly
            ? localizeTerm(this, "merchelloCommon_close", "Close")
            : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        ${!isReadOnly
          ? html`
              <uui-button
                slot="actions"
                label=${isEdit
                  ? localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")
                  : localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
                look="primary"
                color="positive"
                form=${CUSTOMER_EDIT_FORM_ID}
                type="submit"
                ?disabled=${this._isSaving || this._isDeleting}>
                ${this._isSaving
                  ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                  : isEdit
                    ? localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")
                    : localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
              </uui-button>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-form-layout-item {
      margin-bottom: var(--uui-size-space-3);
    }

    uui-input,
    uui-textarea,
    umb-input-member,
    merchello-tag-input {
      width: 100%;
    }

    .address-list {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
      gap: var(--uui-size-space-3);
    }

    .address-card {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .address-card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .address-lines {
      font-size: var(--uui-type-small-size);
      line-height: 1.45;
    }

    .hint {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .marketing-audit-meta {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .field-error {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    #header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      padding: var(--uui-size-space-4) 0;
    }

    #header h3 {
      margin: 0;
      flex: 1;
      font-size: var(--uui-type-h5-size);
      font-weight: 700;
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner uui-icon {
      flex-shrink: 0;
    }

    .anonymized-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
    }

    .anonymized-banner uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .lifecycle-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
    }
  `,
  ];
}

export default MerchelloCustomerEditModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-edit-modal": MerchelloCustomerEditModalElement;
  }
}

