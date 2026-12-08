import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings, refreshStoreSettings } from "@api/store-settings.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { getProvidersViewHref } from "@shared/utils/navigation.js";
import type { AddressDto, SelectOption } from "@shared/types/index.js";
import type { CountryInfo, ServiceRegionDto, WarehouseDetailDto } from "@warehouses/types/warehouses.types.js";
import type { ShippingOptionDto } from "@shipping/types/shipping.types.js";
import { MERCHELLO_SERVICE_REGION_MODAL } from "@warehouses/modals/service-region-modal.token.js";
import { MERCHELLO_SHIPPING_OPTION_DETAIL_MODAL } from "@shipping/modals/shipping-option-detail-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";

function createEmptyAddress(): AddressDto {
  return {
    name: null,
    email: null,
    phone: null,
    company: null,
    addressOne: null,
    addressTwo: null,
    townCity: null,
    countyState: null,
    postalCode: null,
    country: null,
    countryCode: null,
  };
}

/**
 * Simple Mode "Shipping & Delivery" workspace.
 * Manages shipping destinations, delivery rates, and dispatch address against
 * the store's single managed shipping location behind the scenes.
 */
@customElement("merchello-simple-shipping-workspace")
export class MerchelloSimpleShippingWorkspaceElement extends UmbElementMixin(LitElement) {
  @state() private _location: WarehouseDetailDto | null = null;
  @state() private _shippingOptions: ShippingOptionDto[] = [];
  @state() private _countries: CountryInfo[] = [];
  @state() private _addressForm: AddressDto = createEmptyAddress();
  @state() private _isLoading = true;
  @state() private _isSavingAddress = false;
  @state() private _isInitializingLocation = false;
  @state() private _errorMessage: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadData(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const [settings, warehousesResult, countriesResult] = await Promise.all([
      getStoreSettings(true),
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getLocalityCountries(),
    ]);

    if (!this.#isConnected) return;

    if (countriesResult.data) {
      this._countries = countriesResult.data;
    }

    if (warehousesResult.error) {
      this._errorMessage = warehousesResult.error.message;
      this._isLoading = false;
      return;
    }

    const warehouses = warehousesResult.data ?? [];
    const targetId =
      settings.defaultWarehouseId && warehouses.some((w) => w.id === settings.defaultWarehouseId)
        ? settings.defaultWarehouseId
        : warehouses[0]?.id ?? null;

    if (!targetId) {
      this._location = null;
      this._shippingOptions = [];
      this._isLoading = false;
      return;
    }

    const [detailResult, optionsResult] = await Promise.all([
      MerchelloApi.getWarehouseDetail(targetId),
      MerchelloApi.getShippingOptions(),
    ]);

    if (!this.#isConnected) return;

    if (detailResult.error || !detailResult.data) {
      this._errorMessage = detailResult.error?.message ?? "Failed to load shipping configuration.";
      this._isLoading = false;
      return;
    }

    this._location = detailResult.data;
    this._addressForm = {
      ...createEmptyAddress(),
      ...(detailResult.data.address ?? {}),
    };
    this._shippingOptions = (optionsResult.data ?? []).filter((o) => o.warehouseId === targetId);
    this._isLoading = false;
  }

  private async _initializeDefaultLocation(): Promise<void> {
    if (this._isInitializingLocation) return;
    this._isInitializingLocation = true;

    const settings = await getStoreSettings();
    const countryCode = settings.defaultShippingCountry || "US";

    const { data, error } = await MerchelloApi.createWarehouse({
      name: "Primary Location",
      code: "MAIN",
      address: {
        ...createEmptyAddress(),
        countryCode,
      },
    });

    if (!this.#isConnected) return;
    this._isInitializingLocation = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Setup failed", message: error?.message ?? "Could not initialize shipping location." },
      });
      return;
    }

    await MerchelloApi.switchStoreMode("simple");
    await refreshStoreSettings();
    await this._loadData();
  }

  private async _openShippingOptionModal(option?: ShippingOptionDto): Promise<void> {
    if (!this.#modalManager || !this._location) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SHIPPING_OPTION_DETAIL_MODAL, {
      data: {
        option,
        warehouseId: this._location.id,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved && this.#isConnected) {
      await this._loadData();
    }
  }

  private async _deleteShippingOption(option: ShippingOptionDto): Promise<void> {
    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete Shipping Rate",
        content: `Delete "${option.name}" and all of its configured destination rates and rules.`,
        confirmLabel: "Delete",
        color: "danger",
      },
    });

    try {
      await confirm?.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;

    const { error } = await MerchelloApi.deleteShippingOption(option.id);
    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Shipping rate deleted", message: `"${option.name}" has been removed.` },
    });
    await this._loadData();
  }

  private async _openRegionModal(region?: ServiceRegionDto): Promise<void> {
    if (!this.#modalManager || !this._location) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SERVICE_REGION_MODAL, {
      data: {
        warehouseId: this._location.id,
        region,
        existingRegions: this._location.serviceRegions ?? [],
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved && this.#isConnected) {
      await this._loadData();
    }
  }

  private async _deleteRegion(region: ServiceRegionDto): Promise<void> {
    if (!this._location) return;

    const label = region.countryCode === "*" ? "Worldwide" : (region.regionDisplay || region.countryCode);
    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Remove Shipping Destination",
        content: `Remove "${label}" from your shipping destinations.`,
        confirmLabel: "Remove",
        color: "danger",
      },
    });

    try {
      await confirm?.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;

    const { error } = await MerchelloApi.deleteServiceRegion(this._location.id, region.id);
    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to remove destination", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Destination removed", message: `"${label}" was removed.` },
    });
    await this._loadData();
  }

  private _updateAddressField(field: keyof AddressDto, value: string): void {
    this._addressForm = {
      ...this._addressForm,
      [field]: value || null,
    };
  }

  private async _saveDispatchAddress(): Promise<void> {
    if (!this._location || this._isSavingAddress) return;
    this._isSavingAddress = true;

    const { data, error } = await MerchelloApi.updateWarehouse(this._location.id, {
      name: this._location.name,
      code: this._location.code,
      address: this._addressForm,
    });

    if (!this.#isConnected) return;
    this._isSavingAddress = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to save", message: error?.message ?? "Could not save dispatch address." },
      });
      return;
    }

    this._location = data;
    this.#notificationContext?.peek("positive", {
      data: { headline: "Dispatch address saved", message: "Your ship-from address has been updated." },
    });
  }

  private _formatDeliveryWindow(option: ShippingOptionDto): string {
    if (option.isNextDay) return "Next day";
    if (option.daysFrom === option.daysTo) return `${option.daysFrom} day${option.daysFrom === 1 ? "" : "s"}`;
    return `${option.daysFrom}–${option.daysTo} days`;
  }

  private _getCountryOptions(): SelectOption[] {
    return [
      { name: "Select country...", value: "", selected: !this._addressForm.countryCode },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code === this._addressForm.countryCode,
      })),
    ];
  }

  private _renderBody() {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`
        <div class="error-banner" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button look="secondary" compact label="Retry" @click=${this._loadData}>Retry</uui-button>
        </div>
      `;
    }

    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    if (!this._location) {
      return html`
        <uui-box headline="Set Up Shipping">
          <p class="section-description">
            Initialize your store's shipping location so you can define where you ship and configure delivery rates.
          </p>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Initialize Shipping Location"
                  .state=${this._isInitializingLocation ? "waiting" : undefined}
                  ?disabled=${this._isInitializingLocation}
                  @click=${this._initializeDefaultLocation}>
                  Initialize Shipping Location
                </uui-button>
              `
            : nothing}
        </uui-box>
      `;
    }

    const regions = this._location.serviceRegions ?? [];

    return html`
      <uui-box headline="Shipping Rates">
        <div slot="header-actions" class="box-header-actions">
          <uui-button look="secondary" label="Carrier Providers" href=${getProvidersViewHref("shipping")}>
            Carrier Providers
          </uui-button>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Add Shipping Rate"
                  @click=${() => this._openShippingOptionModal()}>
                  Add Shipping Rate
                </uui-button>
              `
            : nothing}
        </div>
        <p class="section-description">
          Configure flat-rate delivery methods, country price overrides, weight tiers, and postcode rules. Live carrier quotes (FedEx, UPS) can also be enabled under Carrier Providers.
        </p>

        ${this._shippingOptions.length === 0
          ? html`<p class="empty-hint">No shipping rates configured yet. Add a rate so customers can check out.</p>`
          : html`
              <div class="table-wrap">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Name</uui-table-head-cell>
                    <uui-table-head-cell>Delivery</uui-table-head-cell>
                    <uui-table-head-cell>Base Rate</uui-table-head-cell>
                    <uui-table-head-cell>Rules</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-col">Actions</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._shippingOptions.map(
                    (opt) => html`
                      <uui-table-row>
                        <uui-table-cell>
                          <div class="option-name-cell">
                            <strong>${opt.name}</strong>
                            ${opt.isNextDay ? html`<uui-tag look="secondary">Next Day</uui-tag>` : nothing}
                          </div>
                        </uui-table-cell>
                        <uui-table-cell>${this._formatDeliveryWindow(opt)}</uui-table-cell>
                        <uui-table-cell>
                          ${opt.fixedCost === 0
                            ? html`<uui-tag color="positive" look="secondary">Free</uui-tag>`
                            : opt.fixedCost != null
                              ? formatCurrency(opt.fixedCost)
                              : "Regional"}
                        </uui-table-cell>
                        <uui-table-cell>
                          <span class="meta-text">
                            ${opt.costCount} rate${opt.costCount === 1 ? "" : "s"} ·
                            ${opt.weightTierCount} tier${opt.weightTierCount === 1 ? "" : "s"} ·
                            ${opt.exclusionCount} exclusion${opt.exclusionCount === 1 ? "" : "s"}
                          </span>
                        </uui-table-cell>
                        ${canWriteSettings
                          ? html`
                              <uui-table-cell class="actions-col">
                                <div class="row-actions">
                                  <uui-button look="secondary" compact label="Edit ${opt.name}" @click=${() => this._openShippingOptionModal(opt)}>
                                    Edit
                                  </uui-button>
                                  <uui-button look="secondary" color="danger" compact label="Delete ${opt.name}" @click=${() => this._deleteShippingOption(opt)}>
                                    <uui-icon name="icon-trash"></uui-icon>
                                  </uui-button>
                                </div>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box headline="Shipping Destinations">
        ${canWriteSettings
          ? html`
              <uui-button slot="header-actions" look="primary" color="positive" label="Add Destination" @click=${() => this._openRegionModal()}>
                Add Destination
              </uui-button>
            `
          : nothing}
        <p class="section-description">
          Control which countries and states/provinces you deliver to. You can include countries broadly and add state-level exclusions (for example, exclude remote regions).
        </p>

        ${regions.length === 0
          ? html`<p class="empty-hint">No destinations restricted. Currently ships everywhere; add specific countries to restrict delivery zones.</p>`
          : html`
              <div class="table-wrap">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Destination</uui-table-head-cell>
                    <uui-table-head-cell>Rule</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-col">Actions</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${regions.map(
                    (region) => html`
                      <uui-table-row>
                        <uui-table-cell>
                          <strong>${region.countryCode === "*" ? "Worldwide (All Countries)" : (region.regionDisplay || region.countryCode)}</strong>
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-tag color=${region.isExcluded ? "danger" : "positive"} look="secondary">
                            ${region.isExcluded ? "Excluded" : "Included"}
                          </uui-tag>
                        </uui-table-cell>
                        ${canWriteSettings
                          ? html`
                              <uui-table-cell class="actions-col">
                                <div class="row-actions">
                                  <uui-button look="secondary" compact label="Edit ${region.regionDisplay || region.countryCode}" @click=${() => this._openRegionModal(region)}>
                                    Edit
                                  </uui-button>
                                  <uui-button look="secondary" color="danger" compact label="Remove ${region.regionDisplay || region.countryCode}" @click=${() => this._deleteRegion(region)}>
                                    <uui-icon name="icon-trash"></uui-icon>
                                  </uui-button>
                                </div>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box headline="Dispatch Address">
        <p class="section-description">
          The ship-from origin address used for shipping labels and live carrier rate quotes.
        </p>

        <umb-property-layout label="Address Line 1">
          <div slot="editor">
            <uui-input
              label="Address Line 1"
              .value=${this._addressForm.addressOne ?? ""}
              @input=${(e: Event) => this._updateAddressField("addressOne", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label="Address Line 2">
          <div slot="editor">
            <uui-input
              label="Address Line 2"
              .value=${this._addressForm.addressTwo ?? ""}
              @input=${(e: Event) => this._updateAddressField("addressTwo", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label="Town / City">
          <div slot="editor">
            <uui-input
              label="Town or City"
              .value=${this._addressForm.townCity ?? ""}
              @input=${(e: Event) => this._updateAddressField("townCity", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label="County / State">
          <div slot="editor">
            <uui-input
              label="County or State"
              .value=${this._addressForm.countyState ?? ""}
              @input=${(e: Event) => this._updateAddressField("countyState", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label="Postcode / ZIP">
          <div slot="editor">
            <uui-input
              label="Postcode or ZIP"
              .value=${this._addressForm.postalCode ?? ""}
              @input=${(e: Event) => this._updateAddressField("postalCode", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label="Country">
          <div slot="editor">
            <uui-select
              label="Dispatch Country"
              .options=${this._getCountryOptions()}
              @change=${(e: Event) => this._updateAddressField("countryCode", (e.target as HTMLSelectElement).value)}>
            </uui-select>
          </div>
        </umb-property-layout>

        ${canWriteSettings
          ? html`
              <div class="save-address-bar">
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save Dispatch Address"
                  .state=${this._isSavingAddress ? "waiting" : undefined}
                  ?disabled=${this._isSavingAddress}
                  @click=${this._saveDispatchAddress}>
                  Save Dispatch Address
                </uui-button>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  override render() {
    return html`
      <umb-workspace-editor headline="Shipping" .enforceNoFooter=${true}>
        <div class="content">
          ${this._renderBody()}
        </div>
      </umb-workspace-editor>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      width: 100%;
      height: 100%;
    }

    .content {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-2);
    }

    .box-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      width: 100%;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .box-header-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .section-description {
      margin: 0 0 var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .empty-hint {
      margin: 0;
      color: var(--uui-color-text-alt);
      padding: var(--uui-size-space-4) 0;
    }

    .meta-text {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .table-wrap {
      overflow-x: auto;
    }

    .option-name-cell {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .actions-col {
      text-align: right;
    }

    .row-actions {
      display: inline-flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    umb-property-layout uui-input,
    umb-property-layout uui-select {
      width: 100%;
    }

    .save-address-bar {
      display: flex;
      justify-content: flex-end;
      margin-top: var(--uui-size-space-4);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }
  `;
}

export default MerchelloSimpleShippingWorkspaceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-simple-shipping-workspace": MerchelloSimpleShippingWorkspaceElement;
  }
}
