import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { TaxGroupDto } from "@orders/types/order.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  ShippingTaxOverrideModalData,
  ShippingTaxOverrideModalValue,
} from "@tax/modals/shipping-tax-override-modal.token.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface CountryOption {
  code: string;
  name: string;
}

interface RegionOption {
  regionCode: string;
  name: string;
}

@customElement("merchello-shipping-tax-override-modal")
export class MerchelloShippingTaxOverrideModalElement extends UmbModalBaseElement<
  ShippingTaxOverrideModalData,
  ShippingTaxOverrideModalValue
> {
  @state() private _isSaving = false;
  @state() private _isLoadingCountries = true;
  @state() private _countriesLoadError: string | null = null;
  @state() private _regionsLoadError: string | null = null;
  @state() private _taxGroupsLoadError: string | null = null;
  @state() private _isLoadingRegions = false;
  @state() private _isLoadingTaxGroups = true;
  @state() private _countryCode = "";
  @state() private _regionCode = "";
  @state() private _shippingTaxGroupId: string | null = null;
  @state() private _countries: CountryOption[] = [];
  @state() private _regions: RegionOption[] = [];
  @state() private _taxGroups: TaxGroupDto[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadCountries();
    this._loadTaxGroups();

    if (this.data?.override) {
      this._countryCode = this.data.override.countryCode;
      this._regionCode = this.data.override.regionCode ?? "";
      this._shippingTaxGroupId = this.data.override.shippingTaxGroupId ?? null;

      // Load regions if editing and country is set
      if (this._countryCode) {
        this._loadRegions(this._countryCode);
      }
    }
  }

  private async _loadCountries(): Promise<void> {
    this._isLoadingCountries = true;

    const { data, error } = await MerchelloApi.getLocalityCountries();
    this._countriesLoadError = error?.message ?? null;
    if (data) {
      this._countries = data.map((c) => ({ code: c.code, name: c.name }));
    }

    this._isLoadingCountries = false;
  }

  private async _loadRegions(countryCode: string): Promise<void> {
    this._isLoadingRegions = true;
    this._regions = [];
    this._regionsLoadError = null;

    const { data, error } = await MerchelloApi.getLocalityRegions(countryCode);
    this._regionsLoadError = error?.message ?? null;
    if (data) {
      this._regions = data.map((r) => ({ regionCode: r.regionCode, name: r.name }));
    }

    this._isLoadingRegions = false;
  }

  private async _loadTaxGroups(): Promise<void> {
    this._isLoadingTaxGroups = true;

    const { data, error } = await MerchelloApi.getTaxGroups();
    this._taxGroupsLoadError = error?.message ?? null;
    if (data) {
      this._taxGroups = data;
    }

    this._isLoadingTaxGroups = false;
  }

  private _handleCountryChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value;
    this._countryCode = value;
    this._regionCode = "";
    this._regions = [];
    this._regionsLoadError = null;

    if (value) {
      this._loadRegions(value);
    }
  }

  /** Options for country dropdown */
  private get _countryOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloTax_selectCountryPlaceholder", "Select a country..."),
        value: "",
        selected: !this._countryCode,
      },
    ];

    this._countries.forEach((c) => {
      options.push({
        name: c.name,
        value: c.code,
        selected: c.code === this._countryCode,
      });
    });

    return options;
  }

  /** Options for region dropdown */
  private get _regionOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloTax_entireCountry", "Entire country (all regions)"),
        value: "",
        selected: !this._regionCode,
      },
    ];

    this._regions.forEach((r) => {
      options.push({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode === this._regionCode,
      });
    });

    return options;
  }

  /** Options for tax group dropdown */
  private get _taxGroupOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(
          this,
          "merchelloTax_noShippingTaxOption",
          "No shipping tax (never taxed)",
        ),
        value: "",
        selected: !this._shippingTaxGroupId,
      },
    ];

    this._taxGroups.forEach((tg) => {
      options.push({
        name: `${tg.name} (${tg.taxPercentage}%)`,
        value: tg.id,
        selected: tg.id === this._shippingTaxGroupId,
      });
    });

    return options;
  }

  private get _loadError(): string | null {
    return this._countriesLoadError ?? this._regionsLoadError ?? this._taxGroupsLoadError;
  }

  private async _retryLoad(): Promise<void> {
    await Promise.all([
      this._countriesLoadError !== null ? this._loadCountries() : undefined,
      this._regionsLoadError !== null ? this._loadRegions(this._countryCode) : undefined,
      this._taxGroupsLoadError !== null ? this._loadTaxGroups() : undefined,
    ]);
  }

  private async _save(): Promise<void> {
    if (this._loadError !== null) return;

    if (!this._countryCode) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloProviders_validation", "Validation"),
          message: localizeTerm(this, "merchelloTax_countryRequired", "Country is required"),
        },
      });
      return;
    }

    this._isSaving = true;

    try {
      if (this.data?.override) {
        // Update existing override
        const result = await MerchelloApi.updateShippingTaxOverride(this.data.override.id, {
          shippingTaxGroupId: this._shippingTaxGroupId || undefined,
        });

        if (result.error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloStatus_error", "Error"),
              message: result.error.message,
            },
          });
          this._isSaving = false;
          return;
        }

        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_success", "Success"),
            message: localizeTerm(
              this,
              "merchelloTax_shippingOverrideUpdated",
              "Shipping tax override updated",
            ),
          },
        });
      } else {
        // Create new override
        const result = await MerchelloApi.createShippingTaxOverride({
          countryCode: this._countryCode.toUpperCase(),
          regionCode: this._regionCode.toUpperCase() || undefined,
          shippingTaxGroupId: this._shippingTaxGroupId || undefined,
        });

        if (result.error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloStatus_error", "Error"),
              message: result.error.message,
            },
          });
          this._isSaving = false;
          return;
        }

        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_success", "Success"),
            message: localizeTerm(
              this,
              "merchelloTax_shippingOverrideAdded",
              "Shipping tax override added",
            ),
          },
        });
      }

      this.modalContext?.setValue({ isSaved: true });
      this.modalContext?.submit();
    } catch (err) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message:
            err instanceof Error
              ? err.message
              : localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
        },
      });
    }

    this._isSaving = false;
  }

  private _close(): void {
    this.modalContext?.reject();
  }

  override render() {
    const isEditing = !!this.data?.override;
    const headline = isEditing
      ? localizeTerm(this, "merchelloTax_editShippingOverride", "Edit Shipping Tax Override")
      : localizeTerm(this, "merchelloTax_addShippingOverride", "Add Shipping Tax Override");
    const submitLabel = isEditing
      ? localizeTerm(this, "merchelloTax_saveOverride", "Save Override")
      : localizeTerm(this, "merchelloTax_addOverride", "Add Override");

    return html`
      <umb-body-layout headline=${headline}>
        <div class="form-content">
          ${this._loadError !== null
            ? html`<merchello-load-error .message=${this._loadError} @retry=${this._retryLoad}></merchello-load-error>`
            : nothing}

          <!-- Info section -->
          <div class="info-box">
            <uui-icon name="icon-info"></uui-icon>
            <span>
              ${localizeTerm(
                this,
                "merchelloTax_shippingOverrideInfo",
                "Regional shipping tax overrides take precedence over global settings. Set a tax group to apply that rate to shipping, or leave empty to indicate shipping is never taxed in this region.",
              )}
            </span>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label" for="countryCode" required>
              ${localizeTerm(this, "merchelloCommon_country", "Country")}
            </uui-label>
            ${this._isLoadingCountries
              ? html`<uui-loader></uui-loader>`
              : html`
                  <uui-select
                    id="countryCode"
                    label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                    .options=${this._countryOptions}
                    ?disabled=${isEditing}
                    @change=${this._handleCountryChange}
                  ></uui-select>
                `}
            <div slot="description">
              ${isEditing
                ? localizeTerm(
                    this,
                    "merchelloTax_countryLockedHint",
                    "Country cannot be changed when editing",
                  )
                : localizeTerm(
                    this,
                    "merchelloTax_selectCountryOverrideHint",
                    "Select the country this override applies to",
                  )}
            </div>
          </uui-form-layout-item>

          ${this._countryCode
            ? html`
                <uui-form-layout-item>
                  <uui-label slot="label" for="stateCode">
                    ${localizeTerm(this, "merchelloCommon_region", "County / State")}
                  </uui-label>
                  ${this._isLoadingRegions
                    ? html`<uui-loader></uui-loader>`
                    : this._regions.length > 0
                      ? html`
                          <uui-select
                            id="stateCode"
                            label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                            .options=${this._regionOptions}
                            ?disabled=${isEditing}
                            @change=${(e: Event) =>
                              (this._regionCode = (e.target as HTMLSelectElement).value)}
                          ></uui-select>
                        `
                      : html`
                          <uui-input
                            id="stateCode"
                            label=${localizeTerm(
                              this,
                              "merchelloTax_regionCodeAria",
                              "County / State code",
                            )}
                            .value=${this._regionCode}
                            ?disabled=${isEditing}
                            @input=${(e: InputEvent) =>
                              (this._regionCode = (e.target as HTMLInputElement).value)}
                            placeholder=${localizeTerm(
                              this,
                              "merchelloTax_regionCodePlaceholder",
                              "Optional: CA, NY, etc.",
                            )}
                          ></uui-input>
                        `}
                  <div slot="description">
                    ${isEditing
                      ? localizeTerm(
                          this,
                          "merchelloTax_regionLockedHint",
                          "Region cannot be changed when editing",
                        )
                      : localizeTerm(
                          this,
                          "merchelloTax_regionOverrideHint",
                          "Optionally set an override for a specific county, state, or province",
                        )}
                  </div>
                </uui-form-layout-item>
              `
            : nothing}

          <uui-form-layout-item>
            <uui-label slot="label" for="taxGroupId">
              ${localizeTerm(this, "merchelloTax_shippingTaxGroup", "Shipping Tax Group")}
            </uui-label>
            ${this._isLoadingTaxGroups
              ? html`<uui-loader></uui-loader>`
              : html`
                  <uui-select
                    id="taxGroupId"
                    label=${localizeTerm(
                      this,
                      "merchelloTax_shippingTaxGroup",
                      "Shipping Tax Group",
                    )}
                    .options=${this._taxGroupOptions}
                    @change=${(e: Event) => {
                      const value = (e.target as HTMLSelectElement).value;
                      this._shippingTaxGroupId = value || null;
                    }}
                  ></uui-select>
                `}
            <div slot="description">
              ${localizeTerm(
                this,
                "merchelloTax_shippingTaxGroupHint",
                "Select a tax group to apply that rate to shipping. Leave empty to indicate shipping is never taxed in this region.",
              )}
            </div>
          </uui-form-layout-item>
        </div>

        <div slot="actions">
          <uui-button
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._close}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${submitLabel}
            ?disabled=${this._isSaving || this._loadError !== null || !this._countryCode}
            @click=${this._save}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${submitLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .form-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .info-box {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }

    .info-box uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-interactive);
    }

    uui-select,
    uui-input {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-3);
    }

    [slot="description"] {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      margin-top: var(--uui-size-space-1);
    }
  `,
  ];
}

export default MerchelloShippingTaxOverrideModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-tax-override-modal": MerchelloShippingTaxOverrideModalElement;
  }
}

