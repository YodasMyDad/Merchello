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
import { formatCountryRegionDisplay } from "@shared/utils/country-presets.js";
import { getProvidersViewHref } from "@shared/utils/navigation.js";
import type { AddressDto, SelectOption } from "@shared/types/index.js";
import type {
  CountryInfo,
  ServiceRegionDto,
  WarehouseDetailDto,
  WarehousePickupHoursEntryDto,
} from "@warehouses/types/warehouses.types.js";
import type { ShippingOptionDto } from "@shipping/types/shipping.types.js";
import { MERCHELLO_SERVICE_REGION_MODAL } from "@warehouses/modals/service-region-modal.token.js";
import { MERCHELLO_SHIPPING_OPTION_DETAIL_MODAL } from "@shipping/modals/shipping-option-detail-modal.token.js";
import {
  getEffectivePickupHours,
  isPickupHoursRangeInvalid,
  type LocalPickupChangeDetail,
} from "@warehouses/components/local-pickup-editor.element.js";
import "@warehouses/components/local-pickup-editor.element.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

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
  @state() private _allowLocalPickup = false;
  @state() private _expectedReadyTimeLabel = "";
  @state() private _pickupInstructions = "";
  @state() private _pickupOperatingHours: WarehousePickupHoursEntryDto[] = [];
  @state() private _isSavingPickup = false;
  @state() private _hasAttemptedPickupSave = false;
  @state() private _pickupError: string | null = null;
  @state() private _isLoading = true;
  @state() private _isSavingAddress = false;
  @state() private _isInitializingLocation = false;
  @state() private _errorMessage: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);
  #isConnected = false;
  #loadGeneration = 0;

  #handleStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this.#loadGeneration++;
    this._location = null;
    this._shippingOptions = [];
    this._addressForm = createEmptyAddress();
    this._allowLocalPickup = false;
    this._expectedReadyTimeLabel = "";
    this._pickupInstructions = "";
    this._pickupOperatingHours = [];
    this._hasAttemptedPickupSave = false;
    this._pickupError = null;
    this._errorMessage = null;
    void this._loadData();
  };

  private get _isAllStoresScope(): boolean {
    const activeId = (this.#storeController.activeStoreId ?? getActiveStoreId() ?? "").toLowerCase();
    return activeId === ALL_STORES_TOKEN;
  }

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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadData(): Promise<void> {
    const generation = ++this.#loadGeneration;

    if (this._isAllStoresScope) {
      this._location = null;
      this._shippingOptions = [];
      this._addressForm = createEmptyAddress();
      this._errorMessage = null;
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const [settings, warehousesResult, countriesResult] = await Promise.all([
      getStoreSettings(true),
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getLocalityCountries(),
    ]);

    if (!this.#isConnected || generation !== this.#loadGeneration) return;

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

    if (!this.#isConnected || generation !== this.#loadGeneration) return;

    if (detailResult.error || !detailResult.data) {
      this._errorMessage =
        detailResult.error?.message ??
        localizeTerm(this, "merchelloShipping_failedToLoadConfig", "Failed to load shipping configuration.");
      this._isLoading = false;
      return;
    }

    this._location = detailResult.data;
    this._addressForm = {
      ...createEmptyAddress(),
      ...(detailResult.data.address ?? {}),
    };
    this._allowLocalPickup = Boolean(detailResult.data.allowLocalPickup);
    this._expectedReadyTimeLabel = detailResult.data.expectedReadyTimeLabel ?? "";
    this._pickupInstructions = detailResult.data.pickupInstructions ?? "";
    this._pickupOperatingHours = getEffectivePickupHours(detailResult.data.pickupOperatingHours);
    this._hasAttemptedPickupSave = false;
    this._pickupError = null;
    this._shippingOptions = (optionsResult.data ?? []).filter((o) => o.warehouseId === targetId);
    this._isLoading = false;
  }

  private async _initializeDefaultLocation(): Promise<void> {
    if (this._isInitializingLocation) return;
    this._isInitializingLocation = true;

    const settings = await getStoreSettings();
    const countryCode = settings.defaultShippingCountry || "US";

    const { data, error } = await MerchelloApi.createWarehouse({
      name: localizeTerm(this, "merchelloShipping_primaryLocation", "Primary Location"),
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
        data: {
          headline: localizeTerm(this, "merchelloShipping_setupFailed", "Setup failed"),
          message:
            error?.message ??
            localizeTerm(
              this,
              "merchelloShipping_couldNotInitialiseLocation",
              "Could not initialise shipping location.",
            ),
        },
      });
      return;
    }

    const switchResult = await MerchelloApi.switchStoreMode("simple");
    if (switchResult.error && this.#isConnected) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_setupFailed", "Setup failed"),
          message: switchResult.error.message,
        },
      });
    }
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

  private _formatOptionDeleteLabel(option: ShippingOptionDto): string {
    const name = option.name || localizeTerm(this, "merchelloWarehouses_unnamed", "Unnamed");
    const details = [this._formatDeliveryWindow(option), option.destinationSummary].filter(Boolean).join(" · ");
    return details ? `${name} (${details})` : name;
  }

  private async _deleteShippingOption(option: ShippingOptionDto): Promise<void> {
    const deleteLabel = this._formatOptionDeleteLabel(option);
    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloShipping_deleteRateHeadline", "Delete Shipping Rate"),
        content: localizeTerm(
          this,
          "merchelloShipping_deleteRateConfirm",
          'Delete "%0%" and all of its configured destination rates and rules.',
          deleteLabel,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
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
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloShipping_rateDeletedHeadline", "Shipping rate deleted"),
        message: localizeTerm(this, "merchelloShipping_namedItemRemoved", '"%0%" has been removed.', option.name ?? ""),
      },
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

  private _getCountryNameMap(): Map<string, string> {
    return new Map(this._countries.map((c) => [c.code.toUpperCase(), c.name]));
  }

  private async _deleteRegion(region: ServiceRegionDto): Promise<void> {
    if (!this._location) return;

    const label = formatCountryRegionDisplay(
      region.countryCode,
      region.regionCode,
      this._getCountryNameMap(),
      localizeTerm(this, "merchelloShipping_worldwide", "Worldwide"),
      region.regionDisplay,
    );
    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloShipping_removeDestinationHeadline", "Remove Shipping Destination"),
        content: localizeTerm(
          this,
          "merchelloShipping_removeDestinationConfirm",
          'Remove "%0%" from your shipping destinations.',
          label,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_remove", "Remove"),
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
        data: {
          headline: localizeTerm(this, "merchelloShipping_failedToRemoveDestination", "Failed to remove destination"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloShipping_destinationRemovedHeadline", "Destination removed"),
        message: localizeTerm(this, "merchelloShipping_namedItemRemoved", '"%0%" has been removed.', label),
      },
    });
    await this._loadData();
  }

  private _handleLocalPickupChange(e: CustomEvent<LocalPickupChangeDetail>): void {
    this._allowLocalPickup = e.detail.allowLocalPickup;
    this._expectedReadyTimeLabel = e.detail.expectedReadyTimeLabel;
    this._pickupInstructions = e.detail.pickupInstructions;
    this._pickupOperatingHours = e.detail.pickupOperatingHours;
    this._pickupError = null;
  }

  private async _saveLocalPickup(): Promise<void> {
    if (!this._location || this._isSavingPickup) return;
    this._hasAttemptedPickupSave = true;
    this._pickupError = null;

    if (this._allowLocalPickup) {
      const hours = getEffectivePickupHours(this._pickupOperatingHours);
      const invalidEntry = hours.find((entry) => isPickupHoursRangeInvalid(entry));
      if (invalidEntry) {
        this._pickupError = localizeTerm(
          this,
          "merchelloShipping_pickupHoursValidationError",
          "Each open pickup day must have a closing time later than its opening time.",
        );
        return;
      }
    }

    this._isSavingPickup = true;
    const { data, error } = await MerchelloApi.updateWarehouse(this._location.id, {
      name: this._location.name,
      code: this._location.code,
      allowLocalPickup: this._allowLocalPickup,
      expectedReadyTimeLabel: this._expectedReadyTimeLabel,
      pickupInstructions: this._pickupInstructions,
      pickupOperatingHours: this._allowLocalPickup
        ? getEffectivePickupHours(this._pickupOperatingHours)
        : this._pickupOperatingHours,
    });

    if (!this.#isConnected) return;
    this._isSavingPickup = false;

    if (error || !data) {
      const message =
        error?.message ??
        localizeTerm(
          this,
          "merchelloShipping_couldNotSavePickupSettings",
          "Could not save Click & Collect settings.",
        );
      this._pickupError = message;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
          message,
        },
      });
      return;
    }

    this._location = data;
    this._allowLocalPickup = Boolean(data.allowLocalPickup);
    this._expectedReadyTimeLabel = data.expectedReadyTimeLabel ?? "";
    this._pickupInstructions = data.pickupInstructions ?? "";
    this._pickupOperatingHours = getEffectivePickupHours(data.pickupOperatingHours);
    this._hasAttemptedPickupSave = false;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloShipping_pickupSettingsSavedHeadline",
          "Click & Collect saved",
        ),
        message: localizeTerm(
          this,
          "merchelloShipping_pickupSettingsSavedMessage",
          "Your local pickup settings have been updated.",
        ),
      },
    });
  }

  private _updateAddressField(field: keyof AddressDto, value: string): void {
    this._addressForm = {
      ...this._addressForm,
      [field]: value || null,
    };
  }

  private _handleDispatchCountryChange(countryCode: string): void {
    const matched = this._countries.find((c) => c.code === countryCode);
    this._addressForm = {
      ...this._addressForm,
      countryCode: countryCode || null,
      country: matched?.name ?? null,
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
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
          message:
            error?.message ??
            localizeTerm(
              this,
              "merchelloShipping_couldNotSaveDispatchAddress",
              "Could not save dispatch address.",
            ),
        },
      });
      return;
    }

    this._location = data;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloShipping_dispatchAddressSavedHeadline", "Dispatch address saved"),
        message: localizeTerm(
          this,
          "merchelloShipping_dispatchAddressSavedMessage",
          "Your ship-from address has been updated.",
        ),
      },
    });
  }

  private _formatDeliveryWindow(option: ShippingOptionDto): string {
    if (option.isNextDay) return localizeTerm(this, "merchelloShipping_nextDay", "Next Day");
    if (option.daysFrom === option.daysTo) {
      return option.daysFrom === 1
        ? localizeTerm(this, "merchelloShipping_daySingular", "%0% day", option.daysFrom)
        : localizeTerm(this, "merchelloShipping_dayPlural", "%0% days", option.daysFrom);
    }
    return localizeTerm(this, "merchelloShipping_daysRange", "%0%–%1% days", option.daysFrom, option.daysTo);
  }

  private _getCountryOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloShipping_selectCountry", "Select country..."),
        value: "",
        selected: !this._addressForm.countryCode,
      },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code === this._addressForm.countryCode,
      })),
    ];
  }

  private _renderBody() {
    if (this._isAllStoresScope) {
      return html`
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_selectStoreToConfigureHeadline",
            "Select a Store to Configure",
          )}>
          <p class="section-description">
            ${localizeTerm(
              this,
              "merchelloSettings_allStoresIntro",
              "Store settings — including base currency, store identity, checkout branding, policies, email theme, order statuses, and document templates — are configured individually per store. Choose a store below to edit its settings.",
            )}
          </p>
        </uui-box>
      `;
    }

    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`
        <div class="error-banner" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            @click=${this._loadData}>
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    if (!this._location) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloShipping_setupShippingHeadline", "Set Up Shipping")}>
          <p class="section-description">
            ${localizeTerm(
              this,
              "merchelloShipping_setupShippingDescription",
              "Initialise your store's shipping location so you can define where you ship and configure delivery rates.",
            )}
          </p>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloShipping_initialiseLocation", "Initialise Shipping Location")}
                  .state=${this._isInitializingLocation ? "waiting" : undefined}
                  ?disabled=${this._isInitializingLocation}
                  @click=${this._initializeDefaultLocation}>
                  ${localizeTerm(this, "merchelloShipping_initialiseLocation", "Initialise Shipping Location")}
                </uui-button>
              `
            : nothing}
        </uui-box>
      `;
    }

    const regions = this._location.serviceRegions ?? [];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloShipping_shippingRates", "Shipping Rates")}>
        <div slot="header-actions" class="box-header-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloShipping_carrierProviders", "Carrier Providers")}
            href=${getProvidersViewHref("shipping")}>
            ${localizeTerm(this, "merchelloShipping_carrierProviders", "Carrier Providers")}
          </uui-button>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloShipping_addShippingRate", "Add Shipping Rate")}
                  @click=${() => this._openShippingOptionModal()}>
                  ${localizeTerm(this, "merchelloShipping_addShippingRate", "Add Shipping Rate")}
                </uui-button>
              `
            : nothing}
        </div>
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloShipping_shippingRatesDescription",
            "Configure flat-rate delivery methods, country price overrides, weight tiers, and postcode rules. Live carrier quotes (FedEx, UPS) can also be enabled under Carrier Providers.",
          )}
        </p>

        ${this._shippingOptions.length === 0
          ? html`<p class="empty-hint">${localizeTerm(this, "merchelloShipping_noShippingRatesYet", "No shipping rates configured yet. Add a rate so customers can check out.")}</p>`
          : html`
              <div class="table-container table-wrap">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_delivery", "Delivery")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_baseRate", "Base Rate")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_rules", "Rules")}</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._shippingOptions.map(
                    (opt) => {
                      const totalTiers =
                        opt.weightTierCount + (opt.priceTierCount ?? 0) + (opt.quantityTierCount ?? 0);
                      const postcodeRuleCount = opt.postcodeRuleCount ?? 0;
                      return html`
                        <uui-table-row>
                          <uui-table-cell>
                            <div class="option-name-stack">
                              <div class="option-name-cell">
                                <strong>${opt.name}</strong>
                                ${opt.isNextDay
                                  ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloShipping_nextDay", "Next Day")}</uui-tag>`
                                  : nothing}
                                ${!opt.isEnabled
                                  ? html`<uui-tag color="default" look="secondary">${localizeTerm(this, "merchelloCommon_disabled", "Disabled")}</uui-tag>`
                                  : nothing}
                              </div>
                              ${opt.destinationSummary
                                ? html`<span class="option-summary">${opt.destinationSummary}</span>`
                                : nothing}
                            </div>
                          </uui-table-cell>
                          <uui-table-cell>${this._formatDeliveryWindow(opt)}</uui-table-cell>
                          <uui-table-cell>
                            ${opt.usesLiveRates
                              ? html`<uui-tag color="default" look="secondary">${localizeTerm(this, "merchelloWarehouses_liveRates", "Live Rates")}</uui-tag>`
                              : opt.fixedCost === 0
                                ? html`<uui-tag color="positive" look="secondary">${opt.costCount > 0
                                    ? localizeTerm(this, "merchelloShipping_freeFallback", "Free fallback")
                                    : localizeTerm(this, "merchelloShipping_free", "Free")}</uui-tag>`
                                : opt.fixedCost != null
                                  ? formatCurrency(opt.fixedCost)
                                  : html`<span class="meta-text">${localizeTerm(this, "merchelloShipping_regionalNoFallback", "Regional (no fallback)")}</span>`}
                          </uui-table-cell>
                          <uui-table-cell>
                            <span class="meta-text">
                              ${opt.costCount === 1
                                ? localizeTerm(this, "merchelloShipping_rateCountSingular", "%0% rate", opt.costCount)
                                : localizeTerm(this, "merchelloShipping_rateCountPlural", "%0% rates", opt.costCount)} ·
                              ${totalTiers === 1
                                ? localizeTerm(this, "merchelloShipping_tierCountSingular", "%0% tier", totalTiers)
                                : localizeTerm(this, "merchelloShipping_tierCountPlural", "%0% tiers", totalTiers)}${postcodeRuleCount > 0
                                ? ` · ${
                                    postcodeRuleCount === 1
                                      ? localizeTerm(this, "merchelloShipping_postcodeRuleCountSingular", "%0% postcode rule", postcodeRuleCount)
                                      : localizeTerm(this, "merchelloShipping_postcodeRuleCountPlural", "%0% postcode rules", postcodeRuleCount)
                                  }`
                                : ""} ·
                              ${opt.exclusionCount === 1
                                ? localizeTerm(this, "merchelloShipping_exclusionCountSingular", "%0% exclusion", opt.exclusionCount)
                                : localizeTerm(this, "merchelloShipping_exclusionCountPlural", "%0% exclusions", opt.exclusionCount)}
                            </span>
                          </uui-table-cell>
                          ${canWriteSettings
                            ? html`
                                <uui-table-cell class="actions-col">
                                  <div class="row-actions">
                                    <uui-button
                                      look="secondary"
                                      compact
                                      label=${localizeTerm(this, "merchelloShipping_editNamedItem", "Edit %0%", this._formatOptionDeleteLabel(opt))}
                                      @click=${() => this._openShippingOptionModal(opt)}>
                                      ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                    </uui-button>
                                    <uui-button
                                      look="secondary"
                                      color="danger"
                                      compact
                                      label=${localizeTerm(this, "merchelloShipping_deleteNamedItem", "Delete %0%", this._formatOptionDeleteLabel(opt))}
                                      @click=${() => this._deleteShippingOption(opt)}>
                                      <uui-icon name="icon-trash"></uui-icon>
                                    </uui-button>
                                  </div>
                                </uui-table-cell>
                              `
                            : nothing}
                        </uui-table-row>
                      `;
                    },
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloShipping_shippingDestinations", "Shipping Destinations")}>
        ${canWriteSettings
          ? html`
              <uui-button
                slot="header-actions"
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloShipping_addDestination", "Add Destination")}
                @click=${() => this._openRegionModal()}>
                ${localizeTerm(this, "merchelloShipping_addDestination", "Add Destination")}
              </uui-button>
            `
          : nothing}
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloShipping_shippingDestinationsDescription",
            "Control which countries and counties/states you deliver to. You can include countries broadly and add region-level exclusions (for example, exclude remote areas).",
          )}
        </p>

        ${regions.length === 0
          ? html`<p class="empty-hint">${localizeTerm(this, "merchelloShipping_noDestinationsRestricted", "No destinations restricted. Currently ships everywhere; add specific countries to restrict delivery zones.")}</p>`
          : html`
              <div class="table-container table-wrap">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_destination", "Destination")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_rule", "Rule")}</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${regions.map((region) => {
                    const displayLabel = formatCountryRegionDisplay(
                      region.countryCode,
                      region.regionCode,
                      this._getCountryNameMap(),
                      localizeTerm(this, "merchelloShipping_worldwideAllCountries", "Worldwide (All Countries)"),
                      region.regionDisplay,
                    );
                    return html`
                      <uui-table-row>
                        <uui-table-cell>
                          <strong>${displayLabel}</strong>
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-tag color=${region.isExcluded ? "danger" : "positive"} look="secondary">
                            ${region.isExcluded
                              ? localizeTerm(this, "merchelloShipping_excluded", "Excluded")
                              : localizeTerm(this, "merchelloShipping_included", "Included")}
                          </uui-tag>
                        </uui-table-cell>
                        ${canWriteSettings
                          ? html`
                              <uui-table-cell class="actions-col">
                                <div class="row-actions">
                                  <uui-button
                                    look="secondary"
                                    compact
                                    label=${localizeTerm(this, "merchelloShipping_editNamedItem", "Edit %0%", displayLabel)}
                                    @click=${() => this._openRegionModal(region)}>
                                    ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  </uui-button>
                                  <uui-button
                                    look="secondary"
                                    color="danger"
                                    compact
                                    label=${localizeTerm(this, "merchelloShipping_removeNamedItem", "Remove %0%", displayLabel)}
                                    @click=${() => this._deleteRegion(region)}>
                                    <uui-icon name="icon-trash"></uui-icon>
                                  </uui-button>
                                </div>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `;
                  })}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloShipping_dispatchAddress", "Dispatch Address")}>
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloShipping_dispatchAddressDescription",
            "The ship-from origin address used for shipping labels and live carrier rate quotes.",
          )}
        </p>

        <umb-property-layout label=${localizeTerm(this, "merchelloShipping_addressLine1", "Address Line 1")}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloShipping_addressLine1", "Address Line 1")}
              .value=${this._addressForm.addressOne ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => this._updateAddressField("addressOne", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label=${localizeTerm(this, "merchelloShipping_addressLine2", "Address Line 2")}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloShipping_addressLine2", "Address Line 2")}
              .value=${this._addressForm.addressTwo ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => this._updateAddressField("addressTwo", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
              .value=${this._addressForm.townCity ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => this._updateAddressField("townCity", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label=${localizeTerm(this, "merchelloCommon_region", "County / State")}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
              .value=${this._addressForm.countyState ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => this._updateAddressField("countyState", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label=${localizeTerm(this, "merchelloCommon_postcode", "Postcode")}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloCommon_postcode", "Postcode")}
              .value=${this._addressForm.postalCode ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => this._updateAddressField("postalCode", (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout label=${localizeTerm(this, "merchelloCommon_country", "Country")}>
          <div slot="editor">
            <uui-select
              label=${localizeTerm(this, "merchelloShipping_dispatchCountry", "Dispatch Country")}
              .options=${this._getCountryOptions()}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) => this._handleDispatchCountryChange((e.target as HTMLSelectElement).value)}>
            </uui-select>
          </div>
        </umb-property-layout>

        ${canWriteSettings
          ? html`
              <div class="save-address-bar">
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloShipping_saveDispatchAddress", "Save Dispatch Address")}
                  .state=${this._isSavingAddress ? "waiting" : undefined}
                  ?disabled=${this._isSavingAddress}
                  @click=${this._saveDispatchAddress}>
                  ${localizeTerm(this, "merchelloShipping_saveDispatchAddress", "Save Dispatch Address")}
                </uui-button>
              </div>
            `
          : nothing}
      </uui-box>

      <merchello-local-pickup-editor
        .allowLocalPickup=${this._allowLocalPickup}
        .expectedReadyTimeLabel=${this._expectedReadyTimeLabel}
        .pickupInstructions=${this._pickupInstructions}
        .pickupOperatingHours=${this._pickupOperatingHours}
        .disabled=${!canWriteSettings}
        .showValidation=${this._hasAttemptedPickupSave}
        @local-pickup-change=${this._handleLocalPickupChange}
      >
        <div slot="footer">
          ${this._pickupError
            ? html`
                <div class="error-banner pickup-error" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._pickupError}</span>
                </div>
              `
            : nothing}
          ${canWriteSettings
            ? html`
                <div class="save-address-bar">
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloShipping_saveLocalPickup", "Save Click & Collect")}
                    .state=${this._isSavingPickup ? "waiting" : undefined}
                    ?disabled=${this._isSavingPickup}
                    @click=${this._saveLocalPickup}>
                    ${localizeTerm(this, "merchelloShipping_saveLocalPickup", "Save Click & Collect")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
      </merchello-local-pickup-editor>
    `;
  }

  override render() {
    return html`
      <umb-workspace-editor headline=${localizeTerm(this, "merchello_shipping", "Shipping")} .enforceNoFooter=${true}>
        <div class="content">
          ${this._renderBody()}
        </div>
      </umb-workspace-editor>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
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

    .option-name-stack {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .option-name-cell {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .option-summary {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .actions-col {
      text-align: end;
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

    .pickup-error {
      margin-top: var(--uui-size-space-4);
    }
  `,
  ];
}

export default MerchelloSimpleShippingWorkspaceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-simple-shipping-workspace": MerchelloSimpleShippingWorkspaceElement;
  }
}
