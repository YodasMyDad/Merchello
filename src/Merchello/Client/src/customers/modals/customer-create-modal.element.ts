import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import type { ConfiguredLanguageDto } from "@localization/types/localization.types.js";
import type { SelectOption } from "@shared/types/index.js";
import type {
  CustomerCreateModalData,
  CustomerCreateModalValue,
} from "@customers/modals/customer-create-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@umbraco-cms/backoffice/member";
import "@shared/components/tag-input.element.js";

const CUSTOMER_CREATE_FORM_ID = "MerchelloCustomerCreateForm";

@customElement("merchello-customer-create-modal")
export class MerchelloCustomerCreateModalElement extends UmbModalBaseElement<
  CustomerCreateModalData,
  CustomerCreateModalValue
> {
  @state() private _email = "";
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _phone = "";
  @state() private _notes = "";
  @state() private _preferredCulture = "";
  @state() private _configuredLanguages: ConfiguredLanguageDto[] = [];
  @state() private _memberKey = "";
  @state() private _tags: string[] = [];
  @state() private _allTags: string[] = [];
  @state() private _isFlagged = false;
  @state() private _acceptsMarketing = false;
  @state() private _taxExempt = false;
  @state() private _taxExemptionNumber = "";
  @state() private _hasAccountTerms = false;
  @state() private _paymentTermsDays = "";
  @state() private _creditLimit = "";
  @state() private _isSaving = false;
  @state() private _errors: Record<string, string> = {};

  #missingChoices = new MerchelloMissingChoicesController(this);
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

  private get _canWriteCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    if (this.data?.email) {
      this._email = this.data.email;
    }
    void this._loadAllTags();
    void this._loadConfiguredLanguages();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadAllTags(): Promise<void> {
    const { data, error } = await MerchelloApi.getAllCustomerTags();
    if (!this.#isConnected) return;
    this.#missingChoices.report("tags", error, () => this._loadAllTags());
    this._allTags = data ?? [];
  }

  private async _loadConfiguredLanguages(): Promise<void> {
    if (typeof MerchelloApi.getConfiguredLanguages !== "function") return;
    const { data, error } = await MerchelloApi.getConfiguredLanguages();
    if (!this.#isConnected) return;
    this.#missingChoices.report("languages", error, () => this._loadConfiguredLanguages());
    if (!data) return;
    this._configuredLanguages = data.languages ?? [];
  }

  private _getPreferredLanguageOptions(): SelectOption[] {
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_preferredLanguageDefault", "Store default"),
        value: "",
        selected: !this._preferredCulture,
      },
    ];

    for (const language of this._configuredLanguages) {
      options.push({
        name: `${language.cultureName} (${language.isoCode})`,
        value: language.isoCode,
        selected: this._preferredCulture.toLowerCase() === language.isoCode.toLowerCase(),
      });
    }

    return options;
  }

  private _validate(): boolean {
    const errors: Record<string, string> = {};
    const email = this._email.trim();

    if (!email) {
      errors.email = localizeTerm(this, "merchelloCustomers_emailRequired", "Email address is required.");
    } else if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) {
      errors.email = localizeTerm(this, "merchelloCustomers_emailInvalid", "Enter a valid email address.");
    }

    if (this._hasAccountTerms && this._paymentTermsDays.trim()) {
      const days = Number(this._paymentTermsDays);
      if (!Number.isInteger(days) || days < 1 || days > 365) {
        errors.paymentTermsDays = localizeTerm(
          this,
          "merchelloCustomers_paymentTermsValidation",
          "Payment terms must be a whole number from 1 to 365.",
        );
      }
    }

    if (this._hasAccountTerms && this._creditLimit.trim()) {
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

  private _clearError(key: string): void {
    if (!this._errors[key]) return;
    const { [key]: _, ...rest } = this._errors;
    this._errors = rest;
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    if (!this._canWriteCustomers || this._isSaving) return;

    const form = e.currentTarget as HTMLFormElement;
    if (!form.checkValidity()) {
      form.reportValidity();
      return;
    }
    if (!this._validate()) return;

    this._isSaving = true;
    this._errors = {};

    const paymentTermsDays =
      this._hasAccountTerms && this._paymentTermsDays.trim()
        ? Number.parseInt(this._paymentTermsDays, 10)
        : null;
    const creditLimit =
      this._hasAccountTerms && this._creditLimit.trim()
        ? Number.parseFloat(this._creditLimit)
        : null;
    const taxExemptionNumber =
      this._taxExempt && this._taxExemptionNumber.trim()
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
      preferredCulture: this._preferredCulture.trim() || null,
      memberKey: this._memberKey || null,
      tags: this._tags,
      isFlagged: this._isFlagged,
      acceptsMarketing: this._acceptsMarketing,
      hasAccountTerms: this._hasAccountTerms,
      paymentTermsDays,
      creditLimit,
    });

    if (!this.#isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errors = {
        general:
          error?.message ||
          localizeTerm(this, "merchelloCustomers_createCustomerFailed", "Unable to create customer."),
      };
      return;
    }

    this.value = { customer: data, isCreated: true };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _handleMemberChange(e: Event): void {
    const picker = e.target as HTMLElement & { value?: string; selection?: string[] };
    const selectedKey = picker.selection?.[0] ?? picker.value ?? "";
    this._memberKey = selectedKey;
  }

  override render() {
    const isReadOnly = !this._canWriteCustomers;
    const currencyCode = getCurrencyCode();
    const currencyStep = String(getCurrencyStep(currencyCode));

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}>
        <div id="main">
          ${this.#missingChoices.render()}
          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}

          <uui-form>
            <form id=${CUSTOMER_CREATE_FORM_ID} @submit=${this._handleSubmit}>
              <div class="sections">
                <uui-box headline=${localizeTerm(this, "merchelloCustomers_contactInformation", "Contact information")}>
                  <div class="form-grid">
                    <uui-form-layout-item>
                      <uui-label slot="label" for="customer-email" required>
                        ${localizeTerm(this, "merchelloCommon_email", "Email")}
                      </uui-label>
                      <uui-input
                        ${umbFocus()}
                        id="customer-email"
                        type="email"
                        required
                        label=${localizeTerm(this, "merchelloCommon_email", "Email")}
                        placeholder=${localizeTerm(this, "merchelloCustomers_emailPlaceholder", "customer@example.com")}
                        .value=${this._email}
                        ?disabled=${isReadOnly}
                        ?invalid=${Boolean(this._errors.email)}
                        @input=${(e: Event) => {
                          this._email = (e.target as HTMLInputElement).value;
                          this._clearError("email");
                        }}>
                      </uui-input>
                      ${this._errors.email
                        ? html`<div class="field-error" role="alert">${this._errors.email}</div>`
                        : nothing}
                    </uui-form-layout-item>

                    <div class="two-col">
                      <uui-form-layout-item>
                        <uui-label slot="label" for="customer-first-name">
                          ${localizeTerm(this, "merchelloCustomers_firstName", "First name")}
                        </uui-label>
                        <uui-input
                          id="customer-first-name"
                          label=${localizeTerm(this, "merchelloCustomers_firstName", "First name")}
                          .value=${this._firstName}
                          ?disabled=${isReadOnly}
                          @input=${(e: Event) => {
                            this._firstName = (e.target as HTMLInputElement).value;
                          }}>
                        </uui-input>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="customer-last-name">
                          ${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}
                        </uui-label>
                        <uui-input
                          id="customer-last-name"
                          label=${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}
                          .value=${this._lastName}
                          ?disabled=${isReadOnly}
                          @input=${(e: Event) => {
                            this._lastName = (e.target as HTMLInputElement).value;
                          }}>
                        </uui-input>
                      </uui-form-layout-item>
                    </div>

                    <div class="two-col">
                      <uui-form-layout-item>
                        <uui-label slot="label" for="customer-phone">
                          ${localizeTerm(this, "merchelloCommon_phone", "Phone")}
                        </uui-label>
                        <uui-input
                          id="customer-phone"
                          type="tel"
                          label=${localizeTerm(this, "merchelloCommon_phone", "Phone")}
                          .value=${this._phone}
                          ?disabled=${isReadOnly}
                          @input=${(e: Event) => {
                            this._phone = (e.target as HTMLInputElement).value;
                          }}>
                        </uui-input>
                      </uui-form-layout-item>

                      ${this._configuredLanguages.length > 0
                        ? html`
                            <uui-form-layout-item>
                              <uui-label slot="label" for="customer-language">
                                ${localizeTerm(this, "merchelloCustomers_preferredLanguage", "Preferred language")}
                              </uui-label>
                              <uui-select
                                id="customer-language"
                                label=${localizeTerm(this, "merchelloCustomers_preferredLanguage", "Preferred language")}
                                .options=${this._getPreferredLanguageOptions()}
                                ?disabled=${isReadOnly}
                                @change=${(e: Event) => {
                                  this._preferredCulture = (e.target as HTMLSelectElement).value ?? "";
                                }}>
                              </uui-select>
                            </uui-form-layout-item>
                          `
                        : nothing}
                    </div>
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloCustomers_accountAndPreferences", "Account & preferences")}>
                  <div class="form-grid">
                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloCustomers_linkedMember", "Linked Umbraco member")}
                      </uui-label>
                      <umb-input-member
                        .max=${1}
                        .value=${this._memberKey}
                        ?readonly=${isReadOnly}
                        @change=${this._handleMemberChange}>
                      </umb-input-member>
                    </uui-form-layout-item>

                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloCustomers_tagsColumn", "Tags")}
                      </uui-label>
                      <merchello-tag-input
                        .tags=${this._tags}
                        .suggestions=${this._allTags}
                        ?disabled=${isReadOnly}
                        placeholder=${localizeTerm(this, "merchelloCustomers_addTagPlaceholder", "Add tag...")}
                        @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                          this._tags = e.detail.tags;
                        }}>
                      </merchello-tag-input>
                    </uui-form-layout-item>

                    <div class="toggle-list">
                      <uui-checkbox
                        label=${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}
                        .checked=${this._acceptsMarketing}
                        ?disabled=${isReadOnly}
                        @change=${(e: Event) => {
                          this._acceptsMarketing = (e.target as HTMLInputElement).checked;
                        }}>
                        ${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}
                      </uui-checkbox>

                      <uui-checkbox
                        label=${localizeTerm(this, "merchelloCustomers_flagForReview", "Flag customer for review")}
                        .checked=${this._isFlagged}
                        ?disabled=${isReadOnly}
                        @change=${(e: Event) => {
                          this._isFlagged = (e.target as HTMLInputElement).checked;
                        }}>
                        ${localizeTerm(this, "merchelloCustomers_flagForReview", "Flag customer for review")}
                      </uui-checkbox>
                    </div>
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloCustomers_taxAndAccountTerms", "Tax & account terms")}>
                  <div class="form-grid">
                    <uui-checkbox
                      label=${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
                      .checked=${this._taxExempt}
                      ?disabled=${isReadOnly}
                      @change=${(e: Event) => {
                        this._taxExempt = (e.target as HTMLInputElement).checked;
                      }}>
                      ${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
                    </uui-checkbox>

                    ${this._taxExempt
                      ? html`
                          <uui-form-layout-item>
                            <uui-label slot="label" for="customer-tax-exemption">
                              ${localizeTerm(this, "merchelloCustomers_taxExemptionNumber", "Tax exemption number")}
                            </uui-label>
                            <uui-input
                              id="customer-tax-exemption"
                              label=${localizeTerm(this, "merchelloCustomers_taxExemptionNumber", "Tax exemption number")}
                              .value=${this._taxExemptionNumber}
                              ?disabled=${isReadOnly}
                              @input=${(e: Event) => {
                                this._taxExemptionNumber = (e.target as HTMLInputElement).value;
                              }}>
                            </uui-input>
                          </uui-form-layout-item>
                        `
                      : nothing}

                    <uui-checkbox
                      label=${localizeTerm(this, "merchelloCustomers_enableAccountTerms", "Enable B2B account terms")}
                      .checked=${this._hasAccountTerms}
                      ?disabled=${isReadOnly}
                      @change=${(e: Event) => {
                        this._hasAccountTerms = (e.target as HTMLInputElement).checked;
                      }}>
                      ${localizeTerm(this, "merchelloCustomers_enableAccountTerms", "Enable B2B account terms")}
                    </uui-checkbox>

                    ${this._hasAccountTerms
                      ? html`
                          <div class="two-col">
                            <uui-form-layout-item>
                              <uui-label slot="label" for="customer-payment-terms">
                                ${localizeTerm(this, "merchelloCustomers_paymentTermsDays", "Payment terms (days)")}
                              </uui-label>
                              <uui-input
                                id="customer-payment-terms"
                                type="number"
                                min="1"
                                max="365"
                                step="1"
                                label=${localizeTerm(this, "merchelloCustomers_paymentTermsDays", "Payment terms (days)")}
                                placeholder="30"
                                .value=${this._paymentTermsDays}
                                ?disabled=${isReadOnly}
                                ?invalid=${Boolean(this._errors.paymentTermsDays)}
                                @input=${(e: Event) => {
                                  this._paymentTermsDays = (e.target as HTMLInputElement).value;
                                  this._clearError("paymentTermsDays");
                                }}>
                              </uui-input>
                              ${this._errors.paymentTermsDays
                                ? html`<div class="field-error" role="alert">${this._errors.paymentTermsDays}</div>`
                                : nothing}
                            </uui-form-layout-item>

                            <uui-form-layout-item>
                              <uui-label slot="label" for="customer-credit-limit">
                                ${localizeTerm(this, "merchelloCustomers_creditLimit", "Credit limit (%0%)", currencyCode)}
                              </uui-label>
                              <uui-input
                                id="customer-credit-limit"
                                type="number"
                                min="0"
                                step=${currencyStep}
                                label=${localizeTerm(this, "merchelloCustomers_creditLimit", "Credit limit (%0%)", currencyCode)}
                                .value=${this._creditLimit}
                                ?disabled=${isReadOnly}
                                ?invalid=${Boolean(this._errors.creditLimit)}
                                @input=${(e: Event) => {
                                  this._creditLimit = (e.target as HTMLInputElement).value;
                                  this._clearError("creditLimit");
                                }}>
                              </uui-input>
                              ${this._errors.creditLimit
                                ? html`<div class="field-error" role="alert">${this._errors.creditLimit}</div>`
                                : nothing}
                            </uui-form-layout-item>
                          </div>
                        `
                      : nothing}
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloCommon_notes", "Notes")}>
                  <uui-textarea
                    id="customer-notes"
                    label=${localizeTerm(this, "merchelloCommon_notes", "Notes")}
                    rows="3"
                    placeholder=${localizeTerm(this, "merchelloCustomers_notesPlaceholder", "Internal staff notes about this customer...")}
                    .value=${this._notes}
                    ?disabled=${isReadOnly}
                    @input=${(e: Event) => {
                      this._notes = (e.target as HTMLTextAreaElement).value;
                    }}>
                  </uui-textarea>
                </uui-box>
              </div>
            </form>
          </uui-form>
        </div>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          ?disabled=${this._isSaving}
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${CUSTOMER_CREATE_FORM_ID}
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
          .state=${this._isSaving ? "waiting" : undefined}
          ?disabled=${this._isSaving || isReadOnly}>
          ${localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
        </uui-button>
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

      .sections {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .form-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .two-col {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-4);
      }

      @media (max-width: 600px) {
        .two-col {
          grid-template-columns: 1fr;
        }
      }

      .toggle-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      uui-input,
      uui-select,
      uui-textarea {
        width: 100%;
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

      .field-error {
        margin-top: var(--uui-size-space-1);
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloCustomerCreateModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-create-modal": MerchelloCustomerCreateModalElement;
  }
}
