import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import type { ProductTypeDto, ProductCollectionDto } from "@products/types/product.types.js";
import type { ProductFilterGroupDto } from "@filters/types/filters.types.js";
import type { WarehouseDto } from "@shipping/types/shipping.types.js";
import { createDefaultProductFeedOptions } from "@product-feed/types/product-feed.types.js";
import type {
  CreateProductFeedDto,
  ProductFeedAttributeDescriptorDto,
  ProductFeedAutoDiscountConfigDto,
  ProductFeedChannelDescriptorDto,
  ProductFeedCustomFieldDto,
  ProductFeedCustomLabelDto,
  ProductFeedDetailDto,
  ProductFeedFilterConfigDto,
  ProductFeedGoogleOptionsDto,
  ProductFeedManualPromotionDto,
  ProductFeedOpenAiOptionsDto,
  ProductFeedOptionsDto,
  ProductFeedPreviewDto,
  ProductFeedRebuildResultDto,
  ProductFeedResolverDescriptorDto,
  UpdateProductFeedDto,
} from "@product-feed/types/product-feed.types.js";
import { MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL } from "@product-feed/modals/product-feed-validation-modal.token.js";
import type { MerchelloProductFeedWorkspaceContext } from "@product-feed/contexts/product-feed-workspace.context.js";
import { MerchelloApi } from "@api/merchello-api.js";
import type { CountryDto } from "@api/merchello-api.js";
import {
  getProductFeedsListHref,
  navigateToProductFeedsList,
  replaceToProductFeedDetail,
} from "@shared/utils/navigation.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";

const LABEL_SLOT_COUNT = 5;

type FeedTab = "general" | "selection" | "promotions" | "custom-labels" | "custom-fields" | "preview";

@customElement("merchello-product-feed-detail")
export class MerchelloProductFeedDetailElement extends UmbElementMixin(LitElement) {
  @state() private _feed?: ProductFeedDetailDto;
  @state() private _isNew = true;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _isRebuilding = false;
  @state() private _isPreviewLoading = false;
  @state() private _loadError: string | null = null;
  @state() private _validationErrors: Record<string, string> = {};
  #permissions = new MerchelloPermissionsController(this);

  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _filterGroups: ProductFilterGroupDto[] = [];
  @state() private _warehouses: WarehouseDto[] = [];
  @state() private _channels: ProductFeedChannelDescriptorDto[] = [];
  @state() private _resolvers: ProductFeedResolverDescriptorDto[] = [];
  @state() private _countries: CountryDto[] = [];

  @state() private _preview?: ProductFeedPreviewDto;
  @state() private _lastRebuild?: ProductFeedRebuildResultDto;

  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";

  @state() private _customLabelArgsText: string[] = Array.from({ length: LABEL_SLOT_COUNT }, () => "{}");
  @state() private _customLabelArgsErrors: string[] = Array.from({ length: LABEL_SLOT_COUNT }, () => "");
  @state() private _customFieldArgsText: string[] = [];
  @state() private _customFieldArgsErrors: string[] = [];
  @state() private _customAttributeModes: boolean[] = [];
  @state() private _isSlugManuallyEdited = false;

  #workspaceContext?: MerchelloProductFeedWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #isConnected = false;

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isLoading &&
        !this._isSaving &&
        Boolean(this._feed) &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite),
    });
    this._initRoutes();

    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloProductFeedWorkspaceContext;
      if (!this.#workspaceContext) return;

      this._isNew = this.#workspaceContext.isNew;

      this.observe(this.#workspaceContext.feed, (feed) => {
        if (!feed) return;
        this._applyFeed(feed);
      }, "_feed");

      this.observe(this.#workspaceContext.isLoading, (isLoading) => {
        this._isLoading = isLoading;
      }, "_isLoading");

      this.observe(this.#workspaceContext.loadError, (error) => {
        this._loadError = error;
      }, "_loadError");
    });

    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });

    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadReferenceData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private _initRoutes(): void {
    const stubComponent = (): HTMLElement => document.createElement("div");
    this._routes = [
      { path: "tab/general", component: stubComponent },
      { path: "tab/selection", component: stubComponent },
      { path: "tab/promotions", component: stubComponent },
      { path: "tab/custom-labels", component: stubComponent },
      { path: "tab/custom-fields", component: stubComponent },
      { path: "tab/preview", component: stubComponent },
      { path: "", redirectTo: "tab/general" },
      { path: "**", redirectTo: "tab/general" },
    ];
  }

  private async _loadReferenceData(): Promise<void> {
    const [productTypes, collections, filterGroups, metadata, countries, warehouses] = await Promise.all([
      MerchelloApi.getProductTypes(),
      MerchelloApi.getProductCollections(),
      MerchelloApi.getFilterGroups(),
      MerchelloApi.getProductFeedMetadata(),
      MerchelloApi.getCountries(),
      MerchelloApi.getWarehouses(),
    ]);

    if (!this.#isConnected) return;

    if (productTypes.data) this._productTypes = productTypes.data;
    if (collections.data) this._collections = collections.data;
    if (filterGroups.data) this._filterGroups = filterGroups.data;
    if (metadata.data) {
      this._channels = metadata.data.channels ?? [];
      this._resolvers = metadata.data.resolvers ?? [];
    } else {
      const resolvers = await MerchelloApi.getProductFeedResolvers();
      if (this.#isConnected && resolvers.data) {
        this._resolvers = resolvers.data;
      }
    }
    if (countries.data) this._countries = countries.data;
    if (warehouses.data) this._warehouses = warehouses.data;
  }

  private _createEmptyFilterConfig(): ProductFeedFilterConfigDto {
    return {
      productTypeIds: [],
      collectionIds: [],
      filterValueGroups: [],
      warehouseIds: [],
      excludeOutOfStock: false,
      excludeDigitalProducts: false,
      excludeHiddenFromSearch: false,
      onlyOnSale: false,
      minPrice: null,
      maxPrice: null,
    };
  }

  private _createEmptyCustomLabel(slot: number): ProductFeedCustomLabelDto {
    return {
      slot,
      key: null,
      sourceType: "static",
      staticValue: null,
      resolverAlias: null,
      args: {},
    };
  }

  private _createEmptyManualPromotion(): ProductFeedManualPromotionDto {
    return {
      promotionId: `manual-${crypto.randomUUID()}`,
      name: "",
      requiresCouponCode: false,
      couponCode: null,
      description: null,
      startsAtUtc: null,
      endsAtUtc: null,
      priority: 1000,
      percentOff: null,
      amountOff: null,
      filterConfig: this._createEmptyFilterConfig(),
    };
  }

  private _normalizeFilterConfig(config?: ProductFeedFilterConfigDto): ProductFeedFilterConfigDto {
    return {
      productTypeIds: [...new Set(config?.productTypeIds ?? [])],
      collectionIds: [...new Set(config?.collectionIds ?? [])],
      filterValueGroups: (config?.filterValueGroups ?? [])
        .map((group) => ({
          filterGroupId: group.filterGroupId,
          filterIds: [...new Set(group.filterIds ?? [])],
        }))
        .filter((group) => group.filterIds.length > 0),
      warehouseIds: [...new Set(config?.warehouseIds ?? [])],
      excludeOutOfStock: config?.excludeOutOfStock ?? false,
      excludeDigitalProducts: config?.excludeDigitalProducts ?? false,
      excludeHiddenFromSearch: config?.excludeHiddenFromSearch ?? false,
      onlyOnSale: config?.onlyOnSale ?? false,
      minPrice: config?.minPrice ?? null,
      maxPrice: config?.maxPrice ?? null,
    };
  }

  private _normalizeOptions(options?: ProductFeedOptionsDto, channel = "google-shopping"): ProductFeedOptionsDto {
    const defaults = createDefaultProductFeedOptions(channel);
    if (!options) {
      return defaults;
    }

    return {
      ...defaults,
      ...options,
      google: {
        ...defaults.google,
        ...(options.google ?? {}),
        promotionDestinations: [...(options.google?.promotionDestinations ?? defaults.google.promotionDestinations)],
      },
      openAi: {
        ...defaults.openAi,
        ...(options.openAi ?? {}),
        targetCountries: [...(options.openAi?.targetCountries ?? defaults.openAi.targetCountries)],
      },
    };
  }

  private _normalizeFeed(feed: ProductFeedDetailDto): ProductFeedDetailDto {
    const channel = feed.channel || "google-shopping";
    const format = feed.format || (channel === "openai" ? "jsonl" : "xml");
    const labelsBySlot = new Map<number, ProductFeedCustomLabelDto>();
    for (const label of feed.customLabels ?? []) {
      if (label.slot < 0 || label.slot >= LABEL_SLOT_COUNT) continue;
      if (labelsBySlot.has(label.slot)) continue;
      labelsBySlot.set(label.slot, {
        slot: label.slot,
        key: label.key ?? null,
        sourceType: label.sourceType || "static",
        staticValue: label.staticValue,
        resolverAlias: label.resolverAlias,
        args: { ...(label.args ?? {}) },
      });
    }

    const customLabels = Array.from({ length: LABEL_SLOT_COUNT }, (_, slot) => {
      return labelsBySlot.get(slot) ?? this._createEmptyCustomLabel(slot);
    });

    return {
      ...feed,
      channel,
      channelLabel: feed.channelLabel || (channel === "openai" ? "OpenAI (ChatGPT Shopping)" : "Google Shopping"),
      format,
      formatLabel: feed.formatLabel || format.toUpperCase(),
      supportsPromotions: feed.supportsPromotions ?? channel === "google-shopping",
      includeTaxInPrice: feed.includeTaxInPrice ?? false,
      filterConfig: this._normalizeFilterConfig(feed.filterConfig),
      customLabels,
      customFields: (feed.customFields ?? []).map((field) => ({
        attribute: field.attribute ?? "",
        sourceType: field.sourceType || "static",
        staticValue: field.staticValue,
        resolverAlias: field.resolverAlias,
        args: { ...(field.args ?? {}) },
      })),
      manualPromotions: (feed.manualPromotions ?? []).map((promotion) => ({
        promotionId: promotion.promotionId,
        name: promotion.name,
        requiresCouponCode: promotion.requiresCouponCode,
        couponCode: promotion.couponCode,
        description: promotion.description,
        startsAtUtc: promotion.startsAtUtc,
        endsAtUtc: promotion.endsAtUtc,
        priority: promotion.priority,
        percentOff: promotion.percentOff,
        amountOff: promotion.amountOff,
        filterConfig: this._normalizeFilterConfig(promotion.filterConfig),
      })),
      autoDiscountConfig: feed.autoDiscountConfig ?? { isEnabled: false, minProfitMarginPercent: 20, googleMerchantId: null },
      options: this._normalizeOptions(feed.options, channel),
    };
  }

  private _applyFeed(feed: ProductFeedDetailDto): void {
    const normalized = this._normalizeFeed(feed);
    this._feed = normalized;
    this._isLoading = false;
    this._isNew = !normalized.id;
    this._loadError = null;
    this._validationErrors = {};

    this._customLabelArgsText = normalized.customLabels.map((label) => this._formatArgs(label.args));
    this._customLabelArgsErrors = Array.from({ length: LABEL_SLOT_COUNT }, () => "");
    this._customFieldArgsText = normalized.customFields.map((field) => this._formatArgs(field.args));
    this._customFieldArgsErrors = normalized.customFields.map(() => "");
    this._customAttributeModes = normalized.customFields.map(() => false);
    this._isSlugManuallyEdited = this._isSlugOverride(normalized.name, normalized.slug);
  }

  private _commitFeed(feed: ProductFeedDetailDto): void {
    this._feed = feed;
  }

  private _getTabHref(tab: FeedTab): string {
    if (!this._routerPath) return `tab/${tab}`;
    return `${this._routerPath}/tab/${tab}`;
  }

  private _getActiveTab(): FeedTab {
    if (this._activePath.includes("tab/selection")) return "selection";
    if (this._activePath.includes("tab/promotions")) return "promotions";
    if (this._activePath.includes("tab/custom-labels")) return "custom-labels";
    if (this._activePath.includes("tab/custom-fields")) return "custom-fields";
    if (this._activePath.includes("tab/preview")) return "preview";
    return "general";
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
  }

  private _toggleIdSelection(ids: string[], id: string, selected: boolean): string[] {
    if (selected) {
      return ids.includes(id) ? ids : [...ids, id];
    }
    return ids.filter((item) => item !== id);
  }

  private _toggleFilterValue(
    config: ProductFeedFilterConfigDto,
    filterGroupId: string,
    filterId: string,
    selected: boolean,
  ): ProductFeedFilterConfigDto {
    const existing = config.filterValueGroups.find((group) => group.filterGroupId === filterGroupId);
    let nextGroups = config.filterValueGroups.filter((group) => group.filterGroupId !== filterGroupId);

    const nextIds = this._toggleIdSelection(existing?.filterIds ?? [], filterId, selected);
    if (nextIds.length > 0) {
      nextGroups = [
        ...nextGroups,
        {
          filterGroupId,
          filterIds: nextIds,
        },
      ];
    }

    return {
      ...config,
      filterValueGroups: nextGroups,
    };
  }

  private _setGeneralField<K extends keyof ProductFeedDetailDto>(field: K, value: ProductFeedDetailDto[K]): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      [field]: value,
    });
  }

  private _setAutoDiscountField(field: keyof ProductFeedAutoDiscountConfigDto, value: unknown): void {
    if (!this._feed) return;
    const config = { ...(this._feed.autoDiscountConfig ?? { isEnabled: false, minProfitMarginPercent: 20, googleMerchantId: null }) };
    (config as Record<string, unknown>)[field] = value;
    this._commitFeed({
      ...this._feed,
      autoDiscountConfig: config,
    });
  }

  private _getActiveChannelDescriptor(): ProductFeedChannelDescriptorDto | undefined {
    const channel = this._feed?.channel || "google-shopping";
    return this._channels.find((c) => c.alias === channel);
  }

  private _isOpenAiChannel(): boolean {
    return (this._feed?.channel || "google-shopping") === "openai";
  }

  private _supportsPromotions(): boolean {
    return this._getActiveChannelDescriptor()?.supportsPromotions ?? !this._isOpenAiChannel();
  }

  private _setChannel(channelAlias: string): void {
    if (!this._feed || this._feed.channel === channelAlias) return;
    const descriptor = this._channels.find((c) => c.alias === channelAlias);
    const defaultFormat = descriptor?.defaultFormat ?? (channelAlias === "openai" ? "jsonl" : "xml");
    const formatDescriptor = descriptor?.supportedFormats.find((f) => f.alias === defaultFormat);
    const nextOptions = this._normalizeOptions(this._feed.options, channelAlias);
    if (channelAlias === "openai" && this._isNew) {
      nextOptions.includeShippingRates = true;
    }

    this._commitFeed({
      ...this._feed,
      channel: channelAlias,
      channelLabel: descriptor?.displayName ?? (channelAlias === "openai" ? "OpenAI (ChatGPT Shopping)" : "Google Shopping"),
      format: defaultFormat,
      formatLabel: formatDescriptor?.displayName ?? defaultFormat.toUpperCase(),
      supportsPromotions: descriptor?.supportsPromotions ?? channelAlias === "google-shopping",
      options: nextOptions,
    });
  }

  private _setFormat(formatAlias: string): void {
    if (!this._feed) return;
    const descriptor = this._getActiveChannelDescriptor();
    const formatDescriptor = descriptor?.supportedFormats.find((f) => f.alias === formatAlias);
    this._commitFeed({
      ...this._feed,
      format: formatAlias,
      formatLabel: formatDescriptor?.displayName ?? formatAlias.toUpperCase(),
    });
  }

  private _setOptionField<K extends keyof ProductFeedOptionsDto>(field: K, value: ProductFeedOptionsDto[K]): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      options: {
        ...this._feed.options,
        [field]: value,
      },
    });
  }

  private _setGoogleOptionField<K extends keyof ProductFeedGoogleOptionsDto>(
    field: K,
    value: ProductFeedGoogleOptionsDto[K],
  ): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      options: {
        ...this._feed.options,
        google: {
          ...this._feed.options.google,
          [field]: value,
        },
      },
    });
  }

  private _setOpenAiOptionField<K extends keyof ProductFeedOpenAiOptionsDto>(
    field: K,
    value: ProductFeedOpenAiOptionsDto[K],
  ): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      options: {
        ...this._feed.options,
        openAi: {
          ...this._feed.options.openAi,
          [field]: value,
        },
      },
    });
  }

  private _setRootFilterField<K extends keyof ProductFeedFilterConfigDto>(
    field: K,
    value: ProductFeedFilterConfigDto[K],
  ): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      filterConfig: {
        ...this._feed.filterConfig,
        [field]: value,
      },
    });
  }

  private _toggleGooglePromotionDestination(destination: string, enabled: boolean): void {
    if (!this._feed) return;
    const current = this._feed.options.google.promotionDestinations ?? [];
    const next = enabled
      ? [...new Set([...current, destination])]
      : current.filter((d) => d !== destination);
    this._setGoogleOptionField("promotionDestinations", next);
  }

  private _getAllowedAttributesForChannel(): ProductFeedAttributeDescriptorDto[] {
    return this._getActiveChannelDescriptor()?.allowedCustomAttributes ?? [];
  }

  private _getAttributeDescriptor(name: string): ProductFeedAttributeDescriptorDto | undefined {
    const normalized = name.trim().toLowerCase().replace(/[\s-]+/g, "_");
    return this._getAllowedAttributesForChannel().find((a) => a.name.toLowerCase() === normalized);
  }

  private _generateSlug(value: string): string {
    if (!value) return "";

    const collapsedWhitespace = value.toLowerCase().replace(/\s+/g, " ");
    const replacedWhitespace = collapsedWhitespace.replace(/ /g, "-");
    const withoutDiacritics = replacedWhitespace
      .normalize("NFD")
      .replace(/[\u0300-\u036f]/g, "");
    const withoutDeniedCharacters = withoutDiacritics.replace(/[^a-zA-Z0-9\-._]/g, "");
    return withoutDeniedCharacters.replace(/-{2,}/g, "-");
  }

  private _isSlugOverride(name: string, slug: string | null | undefined): boolean {
    const currentSlug = slug ?? "";
    if (!currentSlug.trim()) {
      return false;
    }

    return currentSlug !== this._generateSlug(name);
  }

  private _handleNameInput(value: string): void {
    if (!this._feed) return;

    const nextName = value;
    const nextSlug = this._isSlugManuallyEdited
      ? this._feed.slug
      : this._generateSlug(nextName);

    this._commitFeed({
      ...this._feed,
      name: nextName,
      slug: nextSlug,
    });
  }

  private _handleSlugInput(value: string): void {
    if (!this._feed) return;

    const isManualOverride = this._isSlugOverride(this._feed.name, value);
    this._isSlugManuallyEdited = isManualOverride;

    this._commitFeed({
      ...this._feed,
      slug: isManualOverride ? value : this._generateSlug(this._feed.name),
    });
  }

  private _handleRootSelectionChange(
    key: "productTypeIds" | "collectionIds" | "warehouseIds",
    id: string,
    selected: boolean,
  ): void {
    if (!this._feed) return;
    const config = this._feed.filterConfig;
    const nextConfig = {
      ...config,
      [key]: this._toggleIdSelection(config[key] ?? [], id, selected),
    };
    this._commitFeed({
      ...this._feed,
      filterConfig: nextConfig,
    });
  }

  private _handleRootFilterValueChange(filterGroupId: string, filterId: string, selected: boolean): void {
    if (!this._feed) return;
    const nextConfig = this._toggleFilterValue(this._feed.filterConfig, filterGroupId, filterId, selected);
    this._commitFeed({
      ...this._feed,
      filterConfig: nextConfig,
    });
  }

  private _setRootSelectionIds(
    key: "productTypeIds" | "collectionIds" | "warehouseIds",
    ids: string[],
  ): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      filterConfig: {
        ...this._feed.filterConfig,
        [key]: [...new Set(ids)],
      },
    });
  }

  private _setRootFilterGroupSelection(groupId: string, selected: boolean): void {
    if (!this._feed) return;
    const group = this._filterGroups.find((item) => item.id === groupId);
    const groupFilterIds = (group?.filters ?? []).map((filter) => filter.id);

    if (groupFilterIds.length === 0) return;

    this._commitFeed({
      ...this._feed,
      filterConfig: this._toggleFilterGroupValues(this._feed.filterConfig, groupId, groupFilterIds, selected),
    });
  }

  private _updateManualPromotion(index: number, update: (promotion: ProductFeedManualPromotionDto) => ProductFeedManualPromotionDto): void {
    if (!this._feed) return;
    const promotions = this._feed.manualPromotions.map((promotion, i) => {
      return i === index ? update({ ...promotion }) : promotion;
    });
    this._commitFeed({
      ...this._feed,
      manualPromotions: promotions,
    });
  }

  private _addManualPromotion(): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      manualPromotions: [...this._feed.manualPromotions, this._createEmptyManualPromotion()],
    });
  }

  private _removeManualPromotion(index: number): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      manualPromotions: this._feed.manualPromotions.filter((_, i) => i !== index),
    });
  }

  private _handleManualPromotionSelectionChange(
    index: number,
    key: "productTypeIds" | "collectionIds",
    id: string,
    selected: boolean,
  ): void {
    this._updateManualPromotion(index, (promotion) => {
      const config = promotion.filterConfig;
      return {
        ...promotion,
        filterConfig: {
          ...config,
          [key]: this._toggleIdSelection(config[key], id, selected),
        },
      };
    });
  }

  private _handleManualPromotionFilterValueChange(
    index: number,
    filterGroupId: string,
    filterId: string,
    selected: boolean,
  ): void {
    this._updateManualPromotion(index, (promotion) => {
      return {
        ...promotion,
        filterConfig: this._toggleFilterValue(promotion.filterConfig, filterGroupId, filterId, selected),
      };
    });
  }

  private _setManualPromotionSelectionIds(
    index: number,
    key: "productTypeIds" | "collectionIds",
    ids: string[],
  ): void {
    this._updateManualPromotion(index, (promotion) => ({
      ...promotion,
      filterConfig: {
        ...promotion.filterConfig,
        [key]: [...new Set(ids)],
      },
    }));
  }

  private _setManualPromotionFilterGroupSelection(index: number, groupId: string, selected: boolean): void {
    const group = this._filterGroups.find((item) => item.id === groupId);
    const groupFilterIds = (group?.filters ?? []).map((filter) => filter.id);

    if (groupFilterIds.length === 0) return;

    this._updateManualPromotion(index, (promotion) => ({
      ...promotion,
      filterConfig: this._toggleFilterGroupValues(promotion.filterConfig, groupId, groupFilterIds, selected),
    }));
  }

  private _toggleFilterGroupValues(
    config: ProductFeedFilterConfigDto,
    groupId: string,
    filterIds: string[],
    selected: boolean,
  ): ProductFeedFilterConfigDto {
    let nextConfig = { ...config };
    for (const filterId of filterIds) {
      nextConfig = this._toggleFilterValue(nextConfig, groupId, filterId, selected);
    }
    return nextConfig;
  }

  private _getSelectedFilterCount(config: ProductFeedFilterConfigDto, groupId: string): number {
    return config.filterValueGroups.find((group) => group.filterGroupId === groupId)?.filterIds.length ?? 0;
  }

  private _resolveNamesByIds(items: Array<{ id: string; name: string }>, ids: string[]): string[] {
    const byId = new Map(items.map((item) => [item.id, item.name]));
    return ids.map((id) => byId.get(id) ?? id);
  }

  private _formatSentenceValueList(values: string[]): string {
    if (values.length === 0) {
      return "any value";
    }

    const quoted = values.map((value) => `"${value}"`);
    if (quoted.length === 1) {
      return quoted[0];
    }

    if (quoted.length === 2) {
      return `${quoted[0]} or ${quoted[1]}`;
    }

    return `${quoted.slice(0, -1).join(", ")}, or ${quoted[quoted.length - 1]}`;
  }

  private _buildSelectionQueryInfo(config: ProductFeedFilterConfigDto): {
    productTypeNames: string[];
    collectionNames: string[];
    warehouseNames: string[];
    ruleLabels: string[];
    filterGroups: Array<{ groupName: string; valueNames: string[] }>;
    expression: string;
    english: string;
  } {
    const productTypeNames = this._resolveNamesByIds(this._productTypes, config.productTypeIds);
    const collectionNames = this._resolveNamesByIds(this._collections, config.collectionIds);
    const warehouseNames = this._resolveNamesByIds(this._warehouses, config.warehouseIds ?? []);

    const filterGroups = config.filterValueGroups
      .map((selectedGroup) => {
        const group = this._filterGroups.find((item) => item.id === selectedGroup.filterGroupId);
        const filterNames = this._resolveNamesByIds(group?.filters ?? [], selectedGroup.filterIds);
        return {
          groupName: group?.name ?? selectedGroup.filterGroupId,
          valueNames: filterNames,
        };
      })
      .filter((group) => group.valueNames.length > 0);

    const ruleLabels: string[] = [];
    const expressionClauses: string[] = [];
    const englishClauses: string[] = [];

    if (config.excludeOutOfStock) {
      ruleLabels.push("In stock only");
      expressionClauses.push("inStock = TRUE");
      englishClauses.push("stock is available");
    }

    if (config.excludeDigitalProducts) {
      ruleLabels.push("Exclude digital");
      expressionClauses.push("isDigital = FALSE");
      englishClauses.push("product is physical (not digital)");
    }

    if (config.excludeHiddenFromSearch) {
      ruleLabels.push("Exclude hidden");
      expressionClauses.push("hideFromSearch = FALSE");
      englishClauses.push("product is not hidden from search");
    }

    if (config.onlyOnSale) {
      ruleLabels.push("On sale only");
      expressionClauses.push("onSale = TRUE");
      englishClauses.push("product is currently on sale");
    }

    if (config.minPrice != null) {
      ruleLabels.push(`Price >= ${config.minPrice}`);
      expressionClauses.push(`price >= ${config.minPrice}`);
      englishClauses.push(`store price is at least ${config.minPrice}`);
    }

    if (config.maxPrice != null) {
      ruleLabels.push(`Price <= ${config.maxPrice}`);
      expressionClauses.push(`price <= ${config.maxPrice}`);
      englishClauses.push(`store price is at most ${config.maxPrice}`);
    }

    if (warehouseNames.length > 0) {
      expressionClauses.push(`warehouse IN (${warehouseNames.map((name) => `"${name}"`).join(", ")})`);
      englishClauses.push(`warehouse is ${this._formatSentenceValueList(warehouseNames)}`);
    }

    if (productTypeNames.length > 0) {
      expressionClauses.push(`productType IN (${productTypeNames.map((name) => `"${name}"`).join(", ")})`);
      englishClauses.push(`product type is ${this._formatSentenceValueList(productTypeNames)}`);
    }

    if (collectionNames.length > 0) {
      expressionClauses.push(`collection IN (${collectionNames.map((name) => `"${name}"`).join(", ")})`);
      englishClauses.push(`collection is ${this._formatSentenceValueList(collectionNames)}`);
    }

    for (const group of filterGroups) {
      expressionClauses.push(`${group.groupName} IN (${group.valueNames.map((name) => `"${name}"`).join(", ")})`);
      englishClauses.push(`${group.groupName} is ${this._formatSentenceValueList(group.valueNames)}`);
    }

    const expression = expressionClauses.length > 0
      ? expressionClauses.join(" AND ")
      : "TRUE (no selection filters)";

    const english = englishClauses.length > 0
      ? `Include products where ${englishClauses.join(" and ")}.`
      : "Include all eligible products. No eligibility, price, warehouse, product type, collection, or filter-value restrictions are active.";

    return {
      productTypeNames,
      collectionNames,
      warehouseNames,
      ruleLabels,
      filterGroups,
      expression,
      english,
    };
  }

  private _getResolverDescriptor(alias: string | null | undefined): ProductFeedResolverDescriptorDto | undefined {
    if (!alias) {
      return undefined;
    }

    const normalizedAlias = alias.trim().toLowerCase();
    return this._resolvers.find((resolver) => resolver.alias.trim().toLowerCase() === normalizedAlias);
  }

  private _resolverSupportsArgs(alias: string | null | undefined): boolean {
    return this._getResolverDescriptor(alias)?.supportsArgs ?? false;
  }

  private _getResolverHelpText(alias: string | null | undefined): string {
    const resolver = this._getResolverDescriptor(alias);
    if (!resolver) {
      return "Resolver computes a value dynamically for each product.";
    }

    return resolver.helpText?.trim() || resolver.description || "Resolver computes a value dynamically for each product.";
  }

  private _getResolverArgsHelpText(alias: string | null | undefined): string {
    const resolver = this._getResolverDescriptor(alias);
    return resolver?.argsHelpText?.trim() || "Provide a JSON object with simple key/value pairs.";
  }

  private _getResolverArgsExample(alias: string | null | undefined): string {
    const resolver = this._getResolverDescriptor(alias);
    return resolver?.argsExampleJson?.trim() || "{\"key\":\"value\",\"flag\":\"true\"}";
  }

  private _addCustomField(): void {
    if (!this._feed) return;

    const next = {
      ...this._feed,
      customFields: [
        ...this._feed.customFields,
        {
          attribute: "",
          sourceType: "static",
          staticValue: null,
          resolverAlias: null,
          args: {},
        },
      ],
    };
    this._commitFeed(next);
    this._customFieldArgsText = [...this._customFieldArgsText, "{}"];
    this._customFieldArgsErrors = [...this._customFieldArgsErrors, ""];
    this._customAttributeModes = [...this._customAttributeModes, false];
  }

  private _removeCustomField(index: number): void {
    if (!this._feed) return;
    this._commitFeed({
      ...this._feed,
      customFields: this._feed.customFields.filter((_, i) => i !== index),
    });
    this._customFieldArgsText = this._customFieldArgsText.filter((_, i) => i !== index);
    this._customFieldArgsErrors = this._customFieldArgsErrors.filter((_, i) => i !== index);
    this._customAttributeModes = this._customAttributeModes.filter((_, i) => i !== index);
  }

  private _updateCustomField(index: number, update: (field: ProductFeedCustomFieldDto) => ProductFeedCustomFieldDto): void {
    if (!this._feed) return;
    const fields = this._feed.customFields.map((field, i) => {
      return i === index ? update({ ...field, args: { ...field.args } }) : field;
    });
    this._commitFeed({
      ...this._feed,
      customFields: fields,
    });
  }

  private _updateCustomLabel(slot: number, update: (label: ProductFeedCustomLabelDto) => ProductFeedCustomLabelDto): void {
    if (!this._feed) return;
    const labels = this._feed.customLabels.map((label) => {
      return label.slot === slot ? update({ ...label, args: { ...label.args } }) : label;
    });
    this._commitFeed({
      ...this._feed,
      customLabels: labels,
    });
  }

  private _formatArgs(args: Record<string, string>): string {
    if (Object.keys(args).length === 0) return "{}";
    return JSON.stringify(args, null, 2);
  }

  private _parseArgs(input: string): { value?: Record<string, string>; error?: string } {
    const trimmed = input.trim();
    if (!trimmed) {
      return { value: {} };
    }

    try {
      const parsed = JSON.parse(trimmed) as unknown;
      if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
        return { error: "Args must be a JSON object." };
      }

      const args: Record<string, string> = {};
      for (const [key, value] of Object.entries(parsed as Record<string, unknown>)) {
        const normalizedKey = key.trim();
        if (!normalizedKey) continue;

        if (value === null || value === undefined) {
          args[normalizedKey] = "";
          continue;
        }

        if (typeof value === "object") {
          return { error: "Args values must be primitives (string/number/boolean)." };
        }

        args[normalizedKey] = String(value);
      }

      return { value: args };
    } catch {
      return { error: "Invalid JSON in args." };
    }
  }

  private _handleCustomLabelArgsInput(slot: number, input: string): void {
    const nextArgsText = [...this._customLabelArgsText];
    nextArgsText[slot] = input;
    this._customLabelArgsText = nextArgsText;

    const parsed = this._parseArgs(input);
    const nextErrors = [...this._customLabelArgsErrors];
    nextErrors[slot] = parsed.error ?? "";
    this._customLabelArgsErrors = nextErrors;

    if (!parsed.error && parsed.value) {
      this._updateCustomLabel(slot, (label) => ({
        ...label,
        args: parsed.value!,
      }));
    }
  }

  private _handleCustomFieldArgsInput(index: number, input: string): void {
    const nextArgsText = [...this._customFieldArgsText];
    nextArgsText[index] = input;
    this._customFieldArgsText = nextArgsText;

    const parsed = this._parseArgs(input);
    const nextErrors = [...this._customFieldArgsErrors];
    nextErrors[index] = parsed.error ?? "";
    this._customFieldArgsErrors = nextErrors;

    if (!parsed.error && parsed.value) {
      this._updateCustomField(index, (field) => ({
        ...field,
        args: parsed.value!,
      }));
    }
  }

  private _reparseArgsForSave(): boolean {
    if (!this._feed) return false;

    let hasError = false;
    const labelErrors = [...this._customLabelArgsErrors];
    const fieldErrors = [...this._customFieldArgsErrors];

    for (let slot = 0; slot < LABEL_SLOT_COUNT; slot++) {
      const label = this._feed.customLabels.find((item) => item.slot === slot);
      const expectsArgs = label?.sourceType === "resolver" && this._resolverSupportsArgs(label.resolverAlias);
      if (!expectsArgs) {
        labelErrors[slot] = "";
        continue;
      }

      const parsed = this._parseArgs(this._customLabelArgsText[slot] ?? "{}");
      labelErrors[slot] = parsed.error ?? "";
      if (parsed.error) {
        hasError = true;
        continue;
      }

      this._updateCustomLabel(slot, (label) => ({
        ...label,
        args: parsed.value ?? {},
      }));
    }

    for (let i = 0; i < this._feed.customFields.length; i++) {
      const field = this._feed.customFields[i];
      const expectsArgs = field.sourceType === "resolver" && this._resolverSupportsArgs(field.resolverAlias);
      if (!expectsArgs) {
        fieldErrors[i] = "";
        continue;
      }

      const parsed = this._parseArgs(this._customFieldArgsText[i] ?? "{}");
      fieldErrors[i] = parsed.error ?? "";
      if (parsed.error) {
        hasError = true;
        continue;
      }

      this._updateCustomField(i, (field) => ({
        ...field,
        args: parsed.value ?? {},
      }));
    }

    this._customLabelArgsErrors = labelErrors;
    this._customFieldArgsErrors = fieldErrors;
    return !hasError;
  }

  private _validate(): boolean {
    if (!this._feed) return false;

    const errors: Record<string, string> = {};

    if (!this._feed.name.trim()) {
      errors.name = "Name is required.";
    }

    if (!this._feed.countryCode.trim() || this._feed.countryCode.trim().length !== 2) {
      errors.countryCode = "Country code must be 2 letters.";
    }

    if (!this._feed.currencyCode.trim() || this._feed.currencyCode.trim().length !== 3) {
      errors.currencyCode = "Currency code must be 3 letters.";
    }

    if (!this._feed.languageCode.trim()) {
      errors.languageCode = "Language code is required.";
    }

    for (const label of this._feed.customLabels) {
      if (label.sourceType === "resolver" && !label.resolverAlias) {
        errors[`customLabel-${label.slot}`] = "Select a resolver for resolver source type.";
      }
    }

    this._feed.customFields.forEach((field, index) => {
      if (!field.attribute.trim()) {
        errors[`customField-${index}`] = "Attribute is required.";
      }

      if (field.sourceType === "resolver" && !field.resolverAlias) {
        errors[`customFieldResolver-${index}`] = "Select a resolver for resolver source type.";
      }
    });

    this._feed.manualPromotions.forEach((promotion, index) => {
      if (!promotion.promotionId.trim()) {
        errors[`promotionId-${index}`] = "Promotion ID is required.";
      }

      if (!promotion.name.trim()) {
        errors[`promotionName-${index}`] = "Promotion name is required.";
      }

      if (promotion.requiresCouponCode && !promotion.couponCode?.trim()) {
        errors[`promotionCoupon-${index}`] = "Coupon code is required when coupon is enabled.";
      }

      if (promotion.percentOff != null && promotion.amountOff != null) {
        errors[`promotionValue-${index}`] = "Set either percent off or amount off, not both.";
      }
    });

    if (!this._isOpenAiChannel() && this._feed.autoDiscountConfig?.isEnabled) {
      if (!this._feed.autoDiscountConfig.googleMerchantId?.trim()) {
        errors.googleMerchantId = "Google Merchant ID is required when automatic discounts are enabled.";
      }

      const margin = this._feed.autoDiscountConfig.minProfitMarginPercent;
      if (margin < 0 || margin > 100) {
        errors.minProfitMarginPercent = "Minimum profit margin must be between 0 and 100.";
      }
    }

    if (this._isOpenAiChannel()) {
      const openAi = this._feed.options.openAi;
      if (openAi.isEligibleCheckout && !openAi.isEligibleSearch) {
        errors.openAiCheckout = "OpenAI Instant Checkout requires Search Eligibility to be enabled.";
      }

      if (openAi.returnDeadlineInDays != null && openAi.returnDeadlineInDays <= 0) {
        errors.returnDeadlineInDays = "Return deadline must be a positive number of days.";
      }

      if (openAi.storeCountry && openAi.storeCountry.trim().length !== 2) {
        errors.storeCountry = "Store country must be a 2-letter ISO code.";
      }
    }

    const opts = this._feed.options;
    if (opts.maxAdditionalImages < 0 || opts.maxAdditionalImages > 10) {
      errors.maxAdditionalImages = "Max additional images must be between 0 and 10.";
    }

    if (opts.defaultMinHandlingDays != null && opts.defaultMaxHandlingDays != null &&
        opts.defaultMaxHandlingDays < opts.defaultMinHandlingDays) {
      errors.handlingDays = "Max handling days cannot be less than min handling days.";
    }

    this._validationErrors = errors;

    const hasLabelArgErrors = this._feed.customLabels.some((label) =>
      label.sourceType === "resolver" &&
      this._resolverSupportsArgs(label.resolverAlias) &&
      !!this._customLabelArgsErrors[label.slot]);
    const hasFieldArgErrors = this._feed.customFields.some((field, index) =>
      field.sourceType === "resolver" &&
      this._resolverSupportsArgs(field.resolverAlias) &&
      !!this._customFieldArgsErrors[index]);
    const hasArgErrors = hasLabelArgErrors || hasFieldArgErrors;
    return Object.keys(errors).length === 0 && !hasArgErrors;
  }

  private _toRequest(feed: ProductFeedDetailDto): CreateProductFeedDto | UpdateProductFeedDto {
    const channel = feed.channel || "google-shopping";
    const format = feed.format || (channel === "openai" ? "jsonl" : "xml");
    return {
      name: feed.name.trim(),
      slug: feed.slug?.trim() ? feed.slug.trim() : null,
      isEnabled: feed.isEnabled,
      channel,
      format,
      countryCode: feed.countryCode.trim().toUpperCase(),
      currencyCode: feed.currencyCode.trim().toUpperCase(),
      languageCode: feed.languageCode.trim().toLowerCase(),
      includeTaxInPrice: feed.includeTaxInPrice ?? null,
      filterConfig: this._normalizeFilterConfig(feed.filterConfig),
      customLabels: feed.customLabels.map((label) => ({
        slot: label.slot,
        key: label.key?.trim() ? label.key.trim() : null,
        sourceType: label.sourceType,
        staticValue: label.staticValue?.trim() ? label.staticValue.trim() : null,
        resolverAlias: label.resolverAlias?.trim() ? label.resolverAlias.trim() : null,
        args: { ...(label.args ?? {}) },
      })),
      customFields: feed.customFields.map((field) => ({
        attribute: field.attribute.trim(),
        sourceType: field.sourceType,
        staticValue: field.staticValue?.trim() ? field.staticValue.trim() : null,
        resolverAlias: field.resolverAlias?.trim() ? field.resolverAlias.trim() : null,
        args: { ...(field.args ?? {}) },
      })),
      manualPromotions: feed.manualPromotions.map((promotion) => ({
        promotionId: promotion.promotionId.trim(),
        name: promotion.name.trim(),
        requiresCouponCode: promotion.requiresCouponCode,
        couponCode: promotion.couponCode?.trim() ? promotion.couponCode.trim() : null,
        description: promotion.description?.trim() ? promotion.description.trim() : null,
        startsAtUtc: promotion.startsAtUtc,
        endsAtUtc: promotion.endsAtUtc,
        priority: promotion.priority,
        percentOff: promotion.percentOff,
        amountOff: promotion.amountOff,
        filterConfig: this._normalizeFilterConfig(promotion.filterConfig),
      })),
      autoDiscountConfig: {
        isEnabled: feed.autoDiscountConfig?.isEnabled ?? false,
        minProfitMarginPercent: feed.autoDiscountConfig?.minProfitMarginPercent ?? 20,
        googleMerchantId: feed.autoDiscountConfig?.googleMerchantId?.trim() || null,
      },
      options: this._normalizeOptions(feed.options, channel),
    };
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving || !this._feed) return;
    if (!this._reparseArgsForSave() || !this._validate()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Validation failed",
          message: "Check highlighted fields before saving.",
        },
      });
      return;
    }

    this._isSaving = true;
    const request = this._toRequest(this._feed);

    if (this._isNew) {
      const { data, error } = await MerchelloApi.createProductFeed(request);
      if (!this.#isConnected) return;
      this._isSaving = false;

      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: "Create failed",
            message: error?.message ?? "Unable to create product feed.",
          },
        });
        return;
      }

      this._isNew = false;
      this._applyFeed(data);
      this.#workspaceContext?.updateFeed(data);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: "Feed created",
          message: `${data.name} was created. Run Rebuild Now or request the feed URL to generate snapshots.`,
        },
      });
      replaceToProductFeedDetail(data.id);
      return;
    }

    const { data, error } = await MerchelloApi.updateProductFeed(this._feed.id, request);
    if (!this.#isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Save failed",
          message: error?.message ?? "Unable to update product feed.",
        },
      });
      return;
    }

    this._applyFeed(data);
    this.#workspaceContext?.updateFeed(data);
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Feed saved",
        message: `${data.name} has been updated.`,
      },
    });
  }

  private async _handleDelete(): Promise<void> {
    if (!this._feed?.id || this._isNew) return;

    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Action unavailable",
          message: "Delete confirmation is not available right now. Refresh and try again.",
        },
      });
      return;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete Product Feed",
        content: `Delete "${this._feed.name}"? This cannot be undone.`,
        color: "danger",
        confirmLabel: "Delete",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    const { error } = await MerchelloApi.deleteProductFeed(this._feed.id);
    if (!this.#isConnected) return;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Delete failed",
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Feed deleted",
        message: `${this._feed.name} was deleted.`,
      },
    });
    navigateToProductFeedsList();
  }

  private async _reloadCurrentFeed(): Promise<void> {
    if (!this._feed?.id) return;
    const { data } = await MerchelloApi.getProductFeed(this._feed.id);
    if (!this.#isConnected || !data) return;
    this._applyFeed(data);
    this.#workspaceContext?.updateFeed(data);
  }

  private async _handleRebuild(): Promise<void> {
    if (this._isRebuilding || !this._feed?.id || this._isNew) return;

    this._isRebuilding = true;
    const { data, error } = await MerchelloApi.rebuildProductFeed(this._feed.id);
    if (!this.#isConnected) return;
    this._isRebuilding = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Rebuild failed",
          message: error?.message ?? "Unable to rebuild feed.",
        },
      });
      return;
    }

    this._lastRebuild = data;
    if (data.success) {
      const productLabel = data.productItemCount === 1 ? "product" : "products";
      const promotionLabel = data.promotionCount === 1 ? "promotion" : "promotions";
      const message = this._supportsPromotions()
        ? `${data.productItemCount} ${productLabel} and ${data.promotionCount} ${promotionLabel} generated.`
        : `${data.productItemCount} ${productLabel} generated.`;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: "Feed rebuilt",
          message,
        },
      });
    } else {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Rebuild finished with errors",
          message: data.error ?? "Feed rebuild failed.",
        },
      });
    }

    await this._reloadCurrentFeed();
    await this._handlePreview();
  }

  private async _handlePreview(): Promise<void> {
    if (this._isPreviewLoading || !this._feed?.id || this._isNew) return;

    this._isPreviewLoading = true;
    const { data, error } = await MerchelloApi.previewProductFeed(this._feed.id);
    if (!this.#isConnected) return;
    this._isPreviewLoading = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Preview failed",
          message: error?.message ?? "Unable to preview feed.",
        },
      });
      return;
    }

    this._preview = data;
    if (data.error) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Preview returned an error",
          message: data.error,
        },
      });
    }
  }

  private async _openValidationModal(): Promise<void> {
    if (!this._feed?.id || this._isNew || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL, {
      data: {
        feedId: this._feed.id,
        feedName: this._feed.name,
      },
    });

    await modal.onSubmit().catch(() => undefined);
  }

  private async _copyToClipboard(text: string, successMessage: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: "Copied",
          message: successMessage,
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Copy failed",
          message: "Clipboard access is not available.",
        },
      });
    }
  }

  private _toDateTimeLocal(value: string | null): string {
    if (!value) return "";
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return "";
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    const hour = String(date.getHours()).padStart(2, "0");
    const minute = String(date.getMinutes()).padStart(2, "0");
    return `${year}-${month}-${day}T${hour}:${minute}`;
  }

  private _fromDateTimeLocal(value: string): string | null {
    if (!value) return null;
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return null;
    return date.toISOString();
  }

  private _renderErrors(): unknown {
    if (Object.keys(this._validationErrors).length === 0) return nothing;
    const messages = Array.from(new Set(Object.values(this._validationErrors)));
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <strong>Fix the following before saving:</strong>
          <ul>
            ${messages.map((message) => html`<li>${message}</li>`)}
          </ul>
        </div>
      </div>
    `;
  }

  private _renderGeneralTab(): unknown {
    if (!this._feed) return nothing;

    const baseUrl = window.location.origin;
    const isOpenAi = this._isOpenAiChannel();
    const supportsPromotions = this._supportsPromotions();
    const channelDescriptor = this._getActiveChannelDescriptor();
    const options = this._feed.options;
    const formatExtension = this._feed.format || (isOpenAi ? "jsonl" : "xml");
    const productsPath = this._feed.endpointPath || `/api/merchello/feeds/${this._feed.slug}.${formatExtension}`;
    const gzipPath = this._feed.gzipEndpointPath || `${productsPath}.gz`;
    const productsUrl = `${baseUrl}${productsPath}`;
    const gzipUrl = `${baseUrl}${gzipPath}`;
    const promotionsUrl = `${baseUrl}${this._feed.promotionsEndpointPath || `/api/merchello/feeds/${this._feed.slug}/promotions.xml`}`;

    const productsSnapshotStatus = this._feed.hasProductSnapshot
      ? { label: "Ready", color: "positive" as const }
      : this._feed.lastGeneratedUtc
        ? { label: "Missing", color: "warning" as const }
        : { label: "Not generated", color: "default" as const };

    const promotionsSnapshotStatus = this._feed.hasPromotionsSnapshot
      ? { label: "Ready", color: "positive" as const }
      : this._feed.lastGeneratedUtc
        ? { label: "Missing", color: "warning" as const }
        : { label: "Not generated", color: "default" as const };

    const channelOptions = (this._channels.length > 0
      ? this._channels
      : [
          { alias: "google-shopping", displayName: "Google Shopping" },
          { alias: "openai", displayName: "OpenAI (ChatGPT Shopping)" },
        ]).map((c) => ({
      name: c.displayName,
      value: c.alias,
      selected: c.alias === this._feed?.channel,
    }));

    const availableFormats = channelDescriptor?.supportedFormats ?? (isOpenAi
      ? [
          { alias: "jsonl", displayName: "JSONL (JSON Lines — Recommended)", description: "One JSON object per line." },
          { alias: "json", displayName: "JSON (Array)", description: "Standard JSON array." },
          { alias: "csv", displayName: "CSV (Comma-Separated)", description: "RFC 4180 CSV." },
          { alias: "tsv", displayName: "TSV (Tab-Separated)", description: "Tab-delimited text." },
        ]
      : [{ alias: "xml", displayName: "XML (RSS 2.0)", description: "Google Merchant Center RSS 2.0 XML." }]);

    const formatOptions = availableFormats.map((f) => ({
      name: f.displayName,
      value: f.alias,
      selected: f.alias === this._feed?.format,
    }));

    const activeFormatDescription = availableFormats.find((f) => f.alias === this._feed?.format)?.description;

    const countryOptions = this._countries.map((country) => ({
      name: `${country.name} (${country.code})`,
      value: country.code,
      selected: country.code === this._feed?.countryCode,
    }));

    const productIdSourceOptions = [
      { name: "Merchello Product ID (GUID — default)", value: "productId", selected: options.productIdSource !== "sku" },
      { name: "Variant SKU (falls back to GUID if blank)", value: "sku", selected: options.productIdSource === "sku" },
    ];

    const mpnSourceOptions = [
      { name: "Supplier SKU (default)", value: "supplierSku", selected: options.mpnSource === "supplierSku" },
      { name: "Variant SKU", value: "sku", selected: options.mpnSource === "sku" },
      { name: "Supplier SKU, then Variant SKU", value: "supplierSkuOrSku", selected: options.mpnSource === "supplierSkuOrSku" },
      { name: "Do not emit MPN", value: "none", selected: options.mpnSource === "none" },
    ];

    const titleFormatOptions = [
      { name: "Root Name - Variant Name (default)", value: "rootAndVariant", selected: options.titleFormat === "rootAndVariant" },
      { name: "Root Name only", value: "rootOnly", selected: options.titleFormat === "rootOnly" },
      { name: "Variant Name only", value: "variantOnly", selected: options.titleFormat === "variantOnly" },
    ];

    const conditionOptions = [
      { name: "New", value: "new", selected: options.defaultCondition === "new" },
      { name: "Refurbished", value: "refurbished", selected: options.defaultCondition === "refurbished" },
      { name: "Used", value: "used", selected: options.defaultCondition === "used" },
    ];

    const weightUnitOptions = [
      { name: "Kilograms (kg)", value: "kg", selected: options.weightUnit === "kg" },
      { name: "Grams (g)", value: "g", selected: options.weightUnit === "g" },
      { name: "Pounds (lb)", value: "lb", selected: options.weightUnit === "lb" },
      { name: "Ounces (oz)", value: "oz", selected: options.weightUnit === "oz" },
    ];

    const dimensionUnitOptions = [
      { name: "Centimeters (cm)", value: "cm", selected: options.dimensionUnit === "cm" },
      { name: "Inches (in)", value: "in", selected: options.dimensionUnit === "in" },
      { name: "Millimeters (mm)", value: "mm", selected: options.dimensionUnit === "mm" },
      { name: "Meters (m)", value: "m", selected: options.dimensionUnit === "m" },
      { name: "Feet (ft)", value: "ft", selected: options.dimensionUnit === "ft" },
    ];

    const identifierExistsModeOptions = [
      { name: "Auto (emit 'no' when GTIN and Brand+MPN are missing)", value: "auto", selected: options.google.identifierExistsMode === "auto" },
      { name: "Always emit 'no' (custom/handmade goods)", value: "alwaysNo", selected: options.google.identifierExistsMode === "alwaysNo" },
      { name: "Omit identifier_exists", value: "omit", selected: options.google.identifierExistsMode === "omit" },
    ];

    const openAiShippingFormatOptions = [
      { name: "Both structured 'shipping' and flat 'shipping_price'", value: "both", selected: options.openAi.shippingFormat === "both" },
      { name: "Structured 'shipping' only (country:region:service:price)", value: "structured", selected: options.openAi.shippingFormat === "structured" },
      { name: "Flat 'shipping_price' only", value: "priceOnly", selected: options.openAi.shippingFormat === "priceOnly" },
      { name: "Omit shipping fields", value: "none", selected: options.openAi.shippingFormat === "none" },
    ];

    const triStateBoolOptions = (val: boolean | null, trueLabel: string, falseLabel: string, unsetLabel: string) => [
      { name: unsetLabel, value: "", selected: val == null },
      { name: trueLabel, value: "true", selected: val === true },
      { name: falseLabel, value: "false", selected: val === false },
    ];

    return html`
      <uui-box headline="Channel & General Settings">
        <div class="form-stack">
          <umb-property-layout
            label="Feed Channel"
            description=${channelDescriptor?.description || "Choose the target commerce channel for this feed."}
            ?mandatory=${true}>
            <uui-select
              slot="editor"
              label="Feed channel"
              .options=${channelOptions}
              @change=${(event: Event) => this._setChannel((event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="Output Format"
            description=${activeFormatDescription || "Select the file format generated by this feed."}
            ?mandatory=${true}>
            <uui-select
              slot="editor"
              label="Output format"
              .options=${formatOptions}
              @change=${(event: Event) => this._setFormat((event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="Slug"
            description="When created, a short random prefix is prepended before this slug. Edit to change the saved URL slug.">
            <uui-input
              slot="editor"
              label="Slug"
              .value=${this._feed.slug ?? ""}
              @input=${(event: Event) => this._handleSlugInput((event.target as HTMLInputElement).value)}
              maxlength="200"
              placeholder=${isOpenAi ? "openai-shopping-us" : "google-shopping-us"}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Feed Status">
            <uui-toggle
              slot="editor"
              label="Feed enabled"
              ?checked=${this._feed.isEnabled}
              @change=${(event: Event) => this._setGeneralField("isEnabled", (event.target as HTMLInputElement).checked)}>
              Feed enabled
            </uui-toggle>
          </umb-property-layout>
        </div>
      </uui-box>

      <uui-box headline="Market & Pricing Settings">
        <p class="hint">
          Target country, currency, and language govern tax calculation, currency conversion, and regional stock eligibility.
        </p>
        <div class="market-grid">
          <umb-property-layout
            label="Country"
            description="Primary target country (ISO 3166-1 alpha-2)."
            ?mandatory=${true}
            ?invalid=${!!this._validationErrors.countryCode}>
            ${countryOptions.length > 0
              ? html`
                  <uui-select
                    slot="editor"
                    label="Country"
                    .options=${countryOptions}
                    @change=${(event: Event) => this._setGeneralField("countryCode", (event.target as HTMLSelectElement).value)}
                    ?invalid=${!!this._validationErrors.countryCode}>
                  </uui-select>
                `
              : html`
                  <uui-input
                    slot="editor"
                    label="Country code"
                    .value=${this._feed.countryCode}
                    maxlength="2"
                    @input=${(event: Event) =>
                      this._setGeneralField("countryCode", (event.target as HTMLInputElement).value.toUpperCase())}
                    ?invalid=${!!this._validationErrors.countryCode}
                    placeholder="US">
                  </uui-input>
                `}
          </umb-property-layout>

          <umb-property-layout
            label="Currency"
            description="ISO 4217 currency code."
            ?mandatory=${true}
            ?invalid=${!!this._validationErrors.currencyCode}>
            <uui-input
              slot="editor"
              label="Currency code"
              .value=${this._feed.currencyCode}
              maxlength="3"
              @input=${(event: Event) =>
                this._setGeneralField("currencyCode", (event.target as HTMLInputElement).value.toUpperCase())}
              ?invalid=${!!this._validationErrors.currencyCode}
              placeholder="USD">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout
            label="Language"
            description="ISO 639-1 language code (e.g. en)."
            ?mandatory=${true}
            ?invalid=${!!this._validationErrors.languageCode}>
            <uui-input
              slot="editor"
              label="Language code"
              .value=${this._feed.languageCode}
              maxlength="10"
              @input=${(event: Event) =>
                this._setGeneralField("languageCode", (event.target as HTMLInputElement).value.toLowerCase())}
              ?invalid=${!!this._validationErrors.languageCode}
              placeholder="en">
            </uui-input>
          </umb-property-layout>
        </div>

        <div class="grid two-col-grid market-toggle-row">
          <umb-property-layout
            label="Include Tax In Price"
            description="Controls whether emitted prices include target country tax (tax-exclusive for US/CA by default, tax-inclusive elsewhere).">
            <uui-toggle
              slot="editor"
              label="Include tax in price"
              ?checked=${this._feed.includeTaxInPrice}
              @change=${(event: Event) =>
                this._setGeneralField("includeTaxInPrice", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Include tax in price</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Emit Sale Price"
            description="Swap regular price to PreviousPrice and emit sale_price when a valid sale is active.">
            <uui-toggle
              slot="editor"
              label="Emit sale price"
              ?checked=${options.includeSalePrice}
              @change=${(event: Event) => this._setOptionField("includeSalePrice", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Emit sale price</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Scope Stock to Target Country"
            description="Calculate availability and stock counts only from warehouses serving this feed's target country.">
            <uui-toggle
              slot="editor"
              label="Scope stock to target country"
              ?checked=${options.scopeStockToTargetCountry}
              @change=${(event: Event) => this._setOptionField("scopeStockToTargetCountry", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Scope stock to target country</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          ${isOpenAi
            ? html`
                <umb-property-layout
                  label="Include Inventory Quantity"
                  description="Emit numeric sellable stock in OpenAI's inventory_quantity field for tracked items.">
                  <uui-toggle
                    slot="editor"
                    label="Include inventory quantity"
                    ?checked=${options.includeInventoryQuantity}
                    @change=${(event: Event) => this._setOptionField("includeInventoryQuantity", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Include inventory quantity</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>

      <uui-box headline="Product Content, Identifiers & Tracking">
        <div class="grid two-col-grid">
          <umb-property-layout
            label="Item ID Source"
            description="Identifier emitted for g:id (Google) or item_id (OpenAI). Keep stable once submitted.">
            <uui-select
              slot="editor"
              label="Item ID source"
              .options=${productIdSourceOptions}
              @change=${(event: Event) => this._setOptionField("productIdSource", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="MPN Source"
            description="Which SKU field populates Manufacturer Part Number (mpn).">
            <uui-select
              slot="editor"
              label="MPN source"
              .options=${mpnSourceOptions}
              @change=${(event: Event) => this._setOptionField("mpnSource", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="Title Format"
            description="Fallback format when a variant does not specify an explicit Shopping Feed Title.">
            <uui-select
              slot="editor"
              label="Title format"
              .options=${titleFormatOptions}
              @change=${(event: Event) => this._setOptionField("titleFormat", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="Default Condition"
            description="Fallback item condition when not set on the product or variant.">
            <uui-select
              slot="editor"
              label="Default condition"
              .options=${conditionOptions}
              @change=${(event: Event) => this._setOptionField("defaultCondition", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout label="Title Prefix" description="Optional prefix prepended to every emitted title.">
            <uui-input
              slot="editor"
              label="Title prefix"
              .value=${options.titlePrefix ?? ""}
              @input=${(event: Event) => this._setOptionField("titlePrefix", (event.target as HTMLInputElement).value || null)}
              placeholder="e.g. Official">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Title Suffix" description="Optional suffix appended to every emitted title.">
            <uui-input
              slot="editor"
              label="Title suffix"
              .value=${options.titleSuffix ?? ""}
              @input=${(event: Event) => this._setOptionField("titleSuffix", (event.target as HTMLInputElement).value || null)}
              placeholder="e.g. - Free Shipping">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Default Brand" description="Fallback brand when product, variant, and supplier brand are blank.">
            <uui-input
              slot="editor"
              label="Default brand"
              .value=${options.defaultBrand ?? ""}
              @input=${(event: Event) => this._setOptionField("defaultBrand", (event.target as HTMLInputElement).value || null)}
              placeholder="Leave blank to use store name">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Default Category" description="Fallback product category taxonomy path when not set on the product root.">
            <uui-input
              slot="editor"
              label="Default product category"
              .value=${options.defaultProductCategory ?? ""}
              @input=${(event: Event) => this._setOptionField("defaultProductCategory", (event.target as HTMLInputElement).value || null)}
              placeholder="e.g. Apparel & Accessories > Clothing">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout
            label="Fallback Brand to Store Name"
            description="Use the store name as brand when no product, supplier, or default brand is configured.">
            <uui-toggle
              slot="editor"
              label="Fallback brand to store name"
              ?checked=${options.fallbackBrandToStoreName}
              @change=${(event: Event) => this._setOptionField("fallbackBrandToStoreName", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Fallback brand to store name</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          ${!isOpenAi
            ? html`
                <umb-property-layout
                  label="Strip HTML from Descriptions"
                  description="Convert rich-text TipTap/HTML descriptions to clean plain text (recommended by Google; always enforced for OpenAI).">
                  <uui-toggle
                    slot="editor"
                    label="Strip HTML from descriptions"
                    ?checked=${options.stripHtmlFromDescription}
                    @change=${(event: Event) => this._setOptionField("stripHtmlFromDescription", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Strip HTML from descriptions</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout
            label="Enforce Spec Character Limits"
            description="Cleanly truncate titles (>150 chars) and descriptions (>5,000 chars) at word boundaries.">
            <uui-toggle
              slot="editor"
              label="Truncate long fields"
              ?checked=${options.truncateLongFields}
              @change=${(event: Event) => this._setOptionField("truncateLongFields", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Truncate long fields</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Include Additional Images"
            description="Emit secondary product and root gallery images.">
            <uui-toggle
              slot="editor"
              label="Include additional images"
              ?checked=${options.includeAdditionalImages}
              @change=${(event: Event) => this._setOptionField("includeAdditionalImages", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Include additional images</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          ${options.includeAdditionalImages
            ? html`
                <umb-property-layout
                  label="Max Additional Images"
                  description="Maximum gallery images per item (0–10)."
                  ?invalid=${!!this._validationErrors.maxAdditionalImages}>
                  <uui-input
                    slot="editor"
                    label="Max additional images"
                    type="number"
                    min="0"
                    max="10"
                    .value=${String(options.maxAdditionalImages)}
                    @input=${(event: Event) =>
                      this._setOptionField("maxAdditionalImages", parseInt((event.target as HTMLInputElement).value || "0", 10))}>
                  </uui-input>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout label="UTM Source" description="Optional utm_source appended to product links.">
            <uui-input
              slot="editor"
              label="UTM source"
              .value=${options.utmSource ?? ""}
              @input=${(event: Event) => this._setOptionField("utmSource", (event.target as HTMLInputElement).value || null)}
              placeholder=${isOpenAi ? "chatgpt" : "google"}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="UTM Medium" description="Optional utm_medium appended to product links.">
            <uui-input
              slot="editor"
              label="UTM medium"
              .value=${options.utmMedium ?? ""}
              @input=${(event: Event) => this._setOptionField("utmMedium", (event.target as HTMLInputElement).value || null)}
              placeholder="shopping">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="UTM Campaign" description="Optional utm_campaign appended to product links.">
            <uui-input
              slot="editor"
              label="UTM campaign"
              .value=${options.utmCampaign ?? ""}
              @input=${(event: Event) => this._setOptionField("utmCampaign", (event.target as HTMLInputElement).value || null)}
              placeholder="catalog-feed">
            </uui-input>
          </umb-property-layout>
        </div>
      </uui-box>

      <uui-box headline="Shipping, Weight & Dimensions">
        <div class="grid two-col-grid">
          <umb-property-layout
            label="Include Flat-Rate Shipping Costs"
            description=${isOpenAi
              ? "Compute and emit eligible flat-rate shipping prices for the target country."
              : "Emit structured <g:shipping> elements (country, service, price, transit days) from eligible flat-rate shipping options."}>
            <uui-toggle
              slot="editor"
              label="Include shipping rates"
              ?checked=${options.includeShippingRates}
              @change=${(event: Event) => this._setOptionField("includeShippingRates", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Include shipping rates</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Include Tax in Shipping"
            description="Controls whether emitted shipping prices include shipping tax from your active tax provider.">
            <uui-select
              slot="editor"
              label="Include tax in shipping"
              .options=${triStateBoolOptions(options.includeTaxInShipping, "Yes (include shipping tax)", "No (tax-exclusive)", "Auto (follow price tax mode)")}
              @change=${(event: Event) => {
                const v = (event.target as HTMLSelectElement).value;
                this._setOptionField("includeTaxInShipping", v === "" ? null : v === "true");
              }}>
            </uui-select>
          </umb-property-layout>

          ${!isOpenAi
            ? html`
                <umb-property-layout
                  label="Include Shipping Label"
                  description="Emit <g:shipping_label> from the highest-priority eligible shipping option.">
                  <uui-toggle
                    slot="editor"
                    label="Include shipping label"
                    ?checked=${options.includeShippingLabel}
                    @change=${(event: Event) => this._setOptionField("includeShippingLabel", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Include shipping label</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>
              `
            : html`
                <umb-property-layout
                  label="OpenAI Shipping Format"
                  description="Choose whether to emit structured 'shipping' strings, flat 'shipping_price', or both.">
                  <uui-select
                    slot="editor"
                    label="OpenAI shipping format"
                    .options=${openAiShippingFormatOptions}
                    @change=${(event: Event) => this._setOpenAiOptionField("shippingFormat", (event.target as HTMLSelectElement).value)}>
                  </uui-select>
                </umb-property-layout>
              `}

          <umb-property-layout
            label="Include Weight"
            description="Emit packaged weight from product package configurations.">
            <uui-toggle
              slot="editor"
              label="Include shipping weight"
              ?checked=${options.includeShippingWeight}
              @change=${(event: Event) => this._setOptionField("includeShippingWeight", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Include shipping weight</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout label="Weight Unit" description="Unit converted from Merchello's stored kilograms.">
            <uui-select
              slot="editor"
              label="Weight unit"
              .options=${weightUnitOptions}
              @change=${(event: Event) => this._setOptionField("weightUnit", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          <umb-property-layout
            label="Include Dimensions"
            description="Emit length, width, and height from product packages (and variant width/height in Google).">
            <uui-toggle
              slot="editor"
              label="Include dimensions"
              ?checked=${options.includeDimensions}
              @change=${(event: Event) => this._setOptionField("includeDimensions", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Include dimensions</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout label="Dimension Unit" description="Unit converted from Merchello's stored centimeters.">
            <uui-select
              slot="editor"
              label="Dimension unit"
              .options=${dimensionUnitOptions}
              @change=${(event: Event) => this._setOptionField("dimensionUnit", (event.target as HTMLSelectElement).value)}>
            </uui-select>
          </umb-property-layout>

          ${!isOpenAi
            ? html`
                <umb-property-layout
                  label="Min Handling Days"
                  description="Optional default minimum business days before carrier handoff."
                  ?invalid=${!!this._validationErrors.handlingDays}>
                  <uui-input
                    slot="editor"
                    label="Minimum handling days"
                    type="number"
                    min="0"
                    .value=${options.defaultMinHandlingDays == null ? "" : String(options.defaultMinHandlingDays)}
                    @input=${(event: Event) => {
                      const raw = (event.target as HTMLInputElement).value;
                      this._setOptionField("defaultMinHandlingDays", raw === "" ? null : parseInt(raw, 10));
                    }}
                    placeholder="e.g. 1">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  label="Max Handling Days"
                  description="Optional default maximum business days before carrier handoff."
                  ?invalid=${!!this._validationErrors.handlingDays}>
                  <uui-input
                    slot="editor"
                    label="Maximum handling days"
                    type="number"
                    min="0"
                    .value=${options.defaultMaxHandlingDays == null ? "" : String(options.defaultMaxHandlingDays)}
                    @input=${(event: Event) => {
                      const raw = (event.target as HTMLInputElement).value;
                      this._setOptionField("defaultMaxHandlingDays", raw === "" ? null : parseInt(raw, 10));
                    }}
                    placeholder="e.g. 2">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  label="Handling Cutoff Time (2026 Spec)"
                  description="Optional daily same-day order processing cutoff emitted as g:handling_cutoff_time (e.g. 14:00).">
                  <uui-input
                    slot="editor"
                    label="Handling cutoff time"
                    .value=${options.handlingCutoffTime ?? ""}
                    @input=${(event: Event) => this._setOptionField("handlingCutoffTime", (event.target as HTMLInputElement).value || null)}
                    placeholder="e.g. 14:00">
                  </uui-input>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>

      ${!isOpenAi
        ? html`
            <uui-box headline="Google Merchant Center Options">
              <div class="grid two-col-grid">
                <umb-property-layout
                  label="Include Product Type"
                  description="Automatically emit <g:product_type> from Merchello Product Type and primary Collection.">
                  <uui-toggle
                    slot="editor"
                    label="Include product_type"
                    ?checked=${options.google.includeProductType}
                    @change=${(event: Event) => this._setGoogleOptionField("includeProductType", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Include product_type</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                <umb-property-layout
                  label="Identifier Exists Mode"
                  description="Controls how <g:identifier_exists> is emitted when GTIN and Brand+MPN are absent.">
                  <uui-select
                    slot="editor"
                    label="Identifier exists mode"
                    .options=${identifierExistsModeOptions}
                    @change=${(event: Event) => this._setGoogleOptionField("identifierExistsMode", (event.target as HTMLSelectElement).value)}>
                  </uui-select>
                </umb-property-layout>

                <umb-property-layout
                  label="Return Policy Label"
                  description="Optional Merchant Center return policy label emitted as <g:return_policy_label>.">
                  <uui-input
                    slot="editor"
                    label="Return policy label"
                    .value=${options.google.returnPolicyLabel ?? ""}
                    @input=${(event: Event) => this._setGoogleOptionField("returnPolicyLabel", (event.target as HTMLInputElement).value || null)}
                    placeholder="e.g. standard_30_day">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  label="Promotion Destinations"
                  description="Destinations included on items in the Google Promotions XML feed.">
                  <div slot="editor" class="checkbox-grid">
                    ${["Shopping_ads", "Free_listings", "Local_inventory_ads"].map((dest) => html`
                      <uui-checkbox
                        label=${dest}
                        ?checked=${(options.google.promotionDestinations ?? []).includes(dest)}
                        @change=${(event: Event) => this._toggleGooglePromotionDestination(dest, (event.target as HTMLInputElement).checked)}>
                        ${dest}
                      </uui-checkbox>
                    `)}
                  </div>
                </umb-property-layout>
              </div>
            </uui-box>

            <uui-box headline="Google Automatic Discounts">
              <p class="hint">
                Enable Google Automatic Discounts to include cost_of_goods_sold and auto_pricing_min_price
                in your product feed. Google uses these to optimise product prices in Shopping ads.
              </p>
              <umb-property-layout
                label="Enable Automatic Discounts"
                description="When enabled, products with a Cost of Goods value will include pricing data for Google's automated discount system.">
                <uui-toggle
                  slot="editor"
                  label="Enable automatic discounts"
                  ?checked=${this._feed.autoDiscountConfig?.isEnabled ?? false}
                  @change=${(event: Event) => this._setAutoDiscountField("isEnabled", (event.target as HTMLInputElement).checked)}>
                  <uui-visually-hidden>Enable automatic discounts</uui-visually-hidden>
                </uui-toggle>
              </umb-property-layout>

              ${this._feed.autoDiscountConfig?.isEnabled ? html`
                <umb-property-layout
                  label="Google Merchant ID"
                  description="Your Google Merchant Center account ID. Used to validate discount tokens from Google Shopping ads."
                  ?mandatory=${true}
                  ?invalid=${!!this._validationErrors.googleMerchantId}>
                  <uui-input
                    slot="editor"
                    label="Google Merchant ID"
                    .value=${this._feed.autoDiscountConfig?.googleMerchantId ?? ""}
                    @input=${(event: Event) => this._setAutoDiscountField("googleMerchantId", (event.target as HTMLInputElement).value)}
                    placeholder="123456789">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  label="Minimum Profit Margin %"
                  description="The minimum percentage of profit margin to preserve per product. Google will never discount below: COGS + (profit margin x this %)."
                  ?mandatory=${true}
                  ?invalid=${!!this._validationErrors.minProfitMarginPercent}>
                  <uui-input
                    slot="editor"
                    label="Minimum profit margin percentage"
                    type="number"
                    min="0"
                    max="100"
                    step="1"
                    .value=${String(this._feed.autoDiscountConfig?.minProfitMarginPercent ?? 20)}
                    @input=${(event: Event) => this._setAutoDiscountField("minProfitMarginPercent", parseFloat((event.target as HTMLInputElement).value) || 0)}
                    placeholder="20">
                  </uui-input>
                </umb-property-layout>

                <p class="hint">
                  Products need a Cost of Goods value set. Google requires COGS to be between 5% and 95% of the product price.
                </p>
              ` : nothing}
            </uui-box>
          `
        : html`
            <uui-box headline="OpenAI Eligibility, Geo-Tagging & Variant Options">
              <p class="hint">
                Controls ChatGPT Shopping organic discovery, Instant Checkout eligibility, Ads eligibility, and OpenAI geo-tagging fields.
              </p>
              <div class="grid two-col-grid">
                <umb-property-layout
                  label="Eligible for Search (is_eligible_search)"
                  description="Include items in organic ChatGPT Shopping discovery. Required when Instant Checkout is enabled.">
                  <uui-toggle
                    slot="editor"
                    label="Eligible for OpenAI search"
                    ?checked=${options.openAi.isEligibleSearch}
                    @change=${(event: Event) => this._setOpenAiOptionField("isEligibleSearch", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Eligible for OpenAI search</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                <umb-property-layout
                  label="Eligible for Instant Checkout (is_eligible_checkout)"
                  description="Opt items into in-chat checkout. Requires Search Eligibility, Privacy Policy URL, and Terms of Service URL."
                  ?invalid=${!!this._validationErrors.openAiCheckout}>
                  <uui-toggle
                    slot="editor"
                    label="Eligible for OpenAI instant checkout"
                    ?checked=${options.openAi.isEligibleCheckout}
                    @change=${(event: Event) => this._setOpenAiOptionField("isEligibleCheckout", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Eligible for OpenAI instant checkout</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                <umb-property-layout
                  label="Eligible for OpenAI Ads (is_ads_eligible)"
                  description="Optional flag controlling ChatGPT Ads Manager participation.">
                  <uui-select
                    slot="editor"
                    label="OpenAI ads eligibility"
                    .options=${triStateBoolOptions(options.openAi.isAdsEligible, "Yes (true)", "No (false)", "Omit field")}
                    @change=${(event: Event) => {
                      const v = (event.target as HTMLSelectElement).value;
                      this._setOpenAiOptionField("isAdsEligible", v === "" ? null : v === "true");
                    }}>
                  </uui-select>
                </umb-property-layout>

                <umb-property-layout
                  label="Store Origin Country (store_country)"
                  description="2-letter ISO country code where your store operates (defaults to Store Settings country)."
                  ?invalid=${!!this._validationErrors.storeCountry}>
                  <uui-input
                    slot="editor"
                    label="Store country code"
                    maxlength="2"
                    .value=${options.openAi.storeCountry ?? ""}
                    @input=${(event: Event) =>
                      this._setOpenAiOptionField("storeCountry", (event.target as HTMLInputElement).value.toUpperCase() || null)}
                    placeholder=${this._feed.countryCode}>
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  class="full-row"
                  label="Target Countries (target_countries)"
                  description="Comma-separated ISO 3166-1 alpha-2 country codes where items can be sold (leave blank to use primary Country above).">
                  <uui-input
                    slot="editor"
                    label="Target countries"
                    .value=${(options.openAi.targetCountries ?? []).join(", ")}
                    @input=${(event: Event) => {
                      const codes = (event.target as HTMLInputElement).value
                        .split(",")
                        .map((s) => s.trim().toUpperCase())
                        .filter((s) => s.length > 0);
                      this._setOpenAiOptionField("targetCountries", codes);
                    }}
                    placeholder=${`${this._feed.countryCode} (or e.g. US, CA, GB)`}>
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout
                  label="Emit variant_dict"
                  description="Emit structured variant option key/value pairs (e.g. color, size) on multi-variant items.">
                  <uui-toggle
                    slot="editor"
                    label="Emit variant_dict"
                    ?checked=${options.openAi.includeVariantDict}
                    @change=${(event: Event) => this._setOpenAiOptionField("includeVariantDict", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Emit variant_dict</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                <umb-property-layout
                  label="Emit ads_metadata from Custom Labels"
                  description="Serialize configured Custom Labels tab entries into OpenAI's ads_metadata JSON object.">
                  <uui-toggle
                    slot="editor"
                    label="Emit ads_metadata"
                    ?checked=${options.openAi.includeAdsMetadata}
                    @change=${(event: Event) => this._setOpenAiOptionField("includeAdsMetadata", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Emit ads_metadata</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                <umb-property-layout
                  label="Allow Arbitrary Custom Attributes"
                  description="Allow custom merchant-defined attribute names beyond OpenAI's standard catalog fields.">
                  <uui-toggle
                    slot="editor"
                    label="Allow arbitrary custom attributes"
                    ?checked=${options.openAi.allowCustomAttributes}
                    @change=${(event: Event) => this._setOpenAiOptionField("allowCustomAttributes", (event.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Allow arbitrary custom attributes</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>
              </div>
            </uui-box>

            <uui-box headline="OpenAI Seller Identity & Return Policies">
              <p class="hint">
                Leave Seller URL, Privacy Policy, or Terms of Service blank to inherit automatically from Merchello Store Settings &amp; Policies.
              </p>
              <div class="grid two-col-grid">
                <umb-property-layout label="Seller Name Override" description="Populates required seller_name (defaults to Store Name).">
                  <uui-input
                    slot="editor"
                    label="Seller name"
                    .value=${options.openAi.sellerName ?? ""}
                    @input=${(event: Event) => this._setOpenAiOptionField("sellerName", (event.target as HTMLInputElement).value || null)}
                    placeholder="Defaults to Store Name">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout label="Seller URL Override" description="Populates seller_url (defaults to Store Website URL).">
                  <uui-input
                    slot="editor"
                    label="Seller URL"
                    .value=${options.openAi.sellerUrl ?? ""}
                    @input=${(event: Event) => this._setOpenAiOptionField("sellerUrl", (event.target as HTMLInputElement).value || null)}
                    placeholder="https://example.com">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout label="Privacy Policy URL" description="Populates seller_privacy_policy (required for Instant Checkout; defaults to Store Policy).">
                  <uui-input
                    slot="editor"
                    label="Seller privacy policy URL"
                    .value=${options.openAi.sellerPrivacyPolicyUrl ?? ""}
                    @input=${(event: Event) => this._setOpenAiOptionField("sellerPrivacyPolicyUrl", (event.target as HTMLInputElement).value || null)}
                    placeholder="https://example.com/privacy">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout label="Terms of Service URL" description="Populates seller_tos (required for Instant Checkout; defaults to Store Terms).">
                  <uui-input
                    slot="editor"
                    label="Seller terms of service URL"
                    .value=${options.openAi.sellerTosUrl ?? ""}
                    @input=${(event: Event) => this._setOpenAiOptionField("sellerTosUrl", (event.target as HTMLInputElement).value || null)}
                    placeholder="https://example.com/terms">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout label="Accepts Returns (accepts_returns)" description="Tell ChatGPT whether items in this feed are eligible for returns.">
                  <uui-select
                    slot="editor"
                    label="Accepts returns"
                    .options=${triStateBoolOptions(options.openAi.acceptsReturns, "Yes (true)", "No (false)", "Omit field")}
                    @change=${(event: Event) => {
                      const v = (event.target as HTMLSelectElement).value;
                      this._setOpenAiOptionField("acceptsReturns", v === "" ? null : v === "true");
                    }}>
                  </uui-select>
                </umb-property-layout>

                <umb-property-layout
                  label="Return Window (Days)"
                  description="Populates return_deadline_in_days (e.g. 30)."
                  ?invalid=${!!this._validationErrors.returnDeadlineInDays}>
                  <uui-input
                    slot="editor"
                    label="Return deadline in days"
                    type="number"
                    min="1"
                    .value=${options.openAi.returnDeadlineInDays == null ? "" : String(options.openAi.returnDeadlineInDays)}
                    @input=${(event: Event) => {
                      const raw = (event.target as HTMLInputElement).value;
                      this._setOpenAiOptionField("returnDeadlineInDays", raw === "" ? null : parseInt(raw, 10));
                    }}
                    placeholder="e.g. 30">
                  </uui-input>
                </umb-property-layout>

                <umb-property-layout class="full-row" label="Return Policy URL" description="Public HTTPS URL to your returns & refunds policy page (return_policy).">
                  <uui-input
                    slot="editor"
                    label="Return policy URL"
                    .value=${options.openAi.returnPolicyUrl ?? ""}
                    @input=${(event: Event) => this._setOpenAiOptionField("returnPolicyUrl", (event.target as HTMLInputElement).value || null)}
                    placeholder="https://example.com/returns">
                  </uui-input>
                </umb-property-layout>
              </div>
            </uui-box>
          `}

      ${!this._isNew
        ? html`
            <uui-box headline="Feed URLs">
              <umb-property-layout label=${`Products Endpoint (${formatExtension.toUpperCase()})`}>
                <div slot="editor" class="url-row">
                  <uui-input label="Products endpoint URL" .value=${productsUrl} readonly></uui-input>
                  <uui-button
                    look="secondary"
                    compact
                    label="Copy products URL"
                    @click=${() => this._copyToClipboard(productsUrl, "Products URL copied.")}>
                    Copy
                  </uui-button>
                  <uui-button look="secondary" compact label="Open products URL" href=${productsUrl} target="_blank" rel="noopener">
                    Open
                  </uui-button>
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${`Gzip Archive (${formatExtension.toUpperCase()}.GZ)`}
                description=${isOpenAi
                  ? "Compressed snapshot ready for OpenAI SFTP or bulk upload ingestion."
                  : "Compressed archive of the generated product feed."}>
                <div slot="editor" class="url-row">
                  <uui-input label="Gzip endpoint URL" .value=${gzipUrl} readonly></uui-input>
                  <uui-button
                    look="secondary"
                    compact
                    label="Copy gzip URL"
                    @click=${() => this._copyToClipboard(gzipUrl, "Gzip feed URL copied.")}>
                    Copy
                  </uui-button>
                  <uui-button look="secondary" compact label="Download gzip feed" href=${gzipUrl} target="_blank" rel="noopener">
                    Download
                  </uui-button>
                </div>
              </umb-property-layout>

              ${supportsPromotions
                ? html`
                    <umb-property-layout label="Promotions Endpoint (XML)">
                      <div slot="editor" class="url-row">
                        <uui-input label="Promotions endpoint URL" .value=${promotionsUrl} readonly></uui-input>
                        <uui-button
                          look="secondary"
                          compact
                          label="Copy promotions URL"
                          @click=${() => this._copyToClipboard(promotionsUrl, "Promotions URL copied.")}>
                          Copy
                        </uui-button>
                        <uui-button look="secondary" compact label="Open promotions URL" href=${promotionsUrl} target="_blank" rel="noopener">
                          Open
                        </uui-button>
                      </div>
                    </umb-property-layout>
                  `
                : nothing}
            </uui-box>

            <uui-box headline="Generation Status">
              <div class="status-grid">
                <div>
                  <strong>Last generated:</strong>
                  <span>${this._feed.lastGeneratedUtc ? formatRelativeDate(this._feed.lastGeneratedUtc) : "Never"}</span>
                </div>
                <div>
                  <strong>Products snapshot:</strong>
                  <uui-tag
                    class=${productsSnapshotStatus.color === "warning" ? "warning-tag" : ""}
                    color=${productsSnapshotStatus.color}>
                    ${productsSnapshotStatus.label}
                  </uui-tag>
                </div>
                ${supportsPromotions
                  ? html`
                      <div>
                        <strong>Promotions snapshot:</strong>
                        <uui-tag
                          class=${promotionsSnapshotStatus.color === "warning" ? "warning-tag" : ""}
                          color=${promotionsSnapshotStatus.color}>
                          ${promotionsSnapshotStatus.label}
                        </uui-tag>
                      </div>
                    `
                  : nothing}
              </div>

              ${this._feed.lastGenerationError
                ? html`
                    <div class="error-inline">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._feed.lastGenerationError}</span>
                    </div>
                  `
                : nothing}

              <p class="hint">
                Snapshots are cached feed outputs used for public feed responses and fallback behavior.
                They are created during rebuild, scheduled refresh, or when feed URLs are requested.
              </p>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderSelectionChecklist(
    config: ProductFeedFilterConfigDto,
    onProductTypeChange: (id: string, selected: boolean) => void,
    onCollectionChange: (id: string, selected: boolean) => void,
    onFilterValueChange: (groupId: string, filterId: string, selected: boolean) => void,
    onProductTypeToggleAll: (selected: boolean) => void,
    onCollectionToggleAll: (selected: boolean) => void,
    onFilterGroupToggleAll: (groupId: string, selected: boolean) => void,
  ): unknown {
    const productTypeTotal = this._productTypes.length;
    const productTypeSelected = config.productTypeIds.length;
    const allProductTypesSelected = productTypeTotal > 0 && productTypeSelected === productTypeTotal;
    const productTypeStatus = productTypeSelected === 0
      ? `0 of ${productTypeTotal} selected • No restriction (all product types)`
      : allProductTypesSelected
        ? `${productTypeSelected} of ${productTypeTotal} selected • Effectively no restriction`
        : `${productTypeSelected} of ${productTypeTotal} selected • OR logic (any selected type)`;

    const collectionTotal = this._collections.length;
    const collectionSelected = config.collectionIds.length;
    const allCollectionsSelected = collectionTotal > 0 && collectionSelected === collectionTotal;
    const collectionStatus = collectionSelected === 0
      ? `0 of ${collectionTotal} selected • No restriction (all collections + unassigned)`
      : allCollectionsSelected
        ? `${collectionSelected} of ${collectionTotal} selected • OR logic (products must be in at least one collection)`
        : `${collectionSelected} of ${collectionTotal} selected • OR logic (any selected collection)`;

    const queryInfo = this._buildSelectionQueryInfo(config);

    return html`
      <div class="selection-stack">
        <uui-box headline="Effective Query">
          <div class="query-builder">
            <div class="query-builder-header">
              <uui-tag color="default">Live preview</uui-tag>
            </div>

            <p class="query-english">${queryInfo.english}</p>
            <code class="query-expression">${queryInfo.expression}</code>

            <div class="query-groups">
              ${queryInfo.ruleLabels.length > 0
                ? html`
                    <section class="query-group">
                      <strong>Eligibility &amp; Price Rules</strong>
                      <div class="query-tag-list">
                        ${queryInfo.ruleLabels.map((label) => html`<uui-tag class="warning-tag" color="warning">${label}</uui-tag>`)}
                      </div>
                    </section>
                  `
                : nothing}

              ${queryInfo.warehouseNames.length > 0
                ? html`
                    <section class="query-group">
                      <strong>Warehouses</strong>
                      <div class="query-tag-list">
                        ${queryInfo.warehouseNames.map((name) => html`<uui-tag class="warning-tag" color="warning">${name}</uui-tag>`)}
                      </div>
                    </section>
                  `
                : nothing}

              <section class="query-group">
                <strong>Product Types</strong>
                <div class="query-tag-list">
                  ${queryInfo.productTypeNames.length > 0
                    ? queryInfo.productTypeNames.map((name) => html`<uui-tag class="warning-tag" color="warning">${name}</uui-tag>`)
                    : html`<uui-tag color="positive">Any</uui-tag>`}
                </div>
              </section>

              <section class="query-group">
                <strong>Collections</strong>
                <div class="query-tag-list">
                  ${queryInfo.collectionNames.length > 0
                    ? queryInfo.collectionNames.map((name) => html`<uui-tag class="warning-tag" color="warning">${name}</uui-tag>`)
                    : html`<uui-tag color="positive">Any</uui-tag>`}
                </div>
              </section>

              <section class="query-group full-width">
                <strong>Filter Values</strong>
                ${queryInfo.filterGroups.length === 0
                  ? html`
                      <div class="query-tag-list">
                        <uui-tag color="positive">Any</uui-tag>
                      </div>
                    `
                  : html`
                      <div class="query-filter-groups">
                        ${queryInfo.filterGroups.map((group) => html`
                          <div class="query-filter-group">
                            <span class="query-filter-group-name">${group.groupName}</span>
                            <div class="query-tag-list">
                              ${group.valueNames.map((name) => html`<uui-tag class="warning-tag" color="warning">${name}</uui-tag>`)}
                            </div>
                          </div>
                        `)}
                      </div>
                    `}
              </section>
            </div>
          </div>
        </uui-box>

      <uui-box headline="Product Types">
        ${productTypeTotal > 0
          ? html`
              <div class="selection-toolbar">
                <div class="selection-meta">
                  <span class="selection-count">${productTypeStatus}</span>
                  <div class="selection-actions">
                    <uui-button
                      compact
                      look="secondary"
                      ?disabled=${allProductTypesSelected}
                      @click=${() => onProductTypeToggleAll(true)}>
                      Select all
                    </uui-button>
                    <uui-button
                      compact
                      look="secondary"
                      ?disabled=${productTypeSelected === 0}
                      @click=${() => onProductTypeToggleAll(false)}>
                      Clear
                    </uui-button>
                  </div>
                </div>
              </div>
              <p class="hint selection-hint">
                Matches products with any selected product type (OR).
              </p>
            `
          : nothing}
        ${this._productTypes.length === 0
          ? html`<p class="hint">No product types found.</p>`
          : html`
              <div class="checkbox-grid">
                ${this._productTypes.map((productType) => {
                  const checked = config.productTypeIds.includes(productType.id);
                  return html`
                    <uui-checkbox
                      label=${productType.name}
                      ?checked=${checked}
                      @change=${(event: Event) =>
                        onProductTypeChange(productType.id, (event.target as HTMLInputElement).checked)}>
                      ${productType.name}
                    </uui-checkbox>
                  `;
                })}
              </div>
            `}
      </uui-box>

      <uui-box headline="Collections">
        ${collectionTotal > 0
          ? html`
              <div class="selection-toolbar">
                <div class="selection-meta">
                  <span class="selection-count">${collectionStatus}</span>
                  <div class="selection-actions">
                    <uui-button
                      compact
                      look="secondary"
                      ?disabled=${allCollectionsSelected}
                      @click=${() => onCollectionToggleAll(true)}>
                      Select all
                    </uui-button>
                    <uui-button
                      compact
                      look="secondary"
                      ?disabled=${collectionSelected === 0}
                      @click=${() => onCollectionToggleAll(false)}>
                      Clear
                    </uui-button>
                  </div>
                </div>
              </div>
              <p class="hint selection-hint">
                Matches products in any selected collection (OR). If any collection is selected, products with no collections are excluded.
              </p>
            `
          : nothing}
        ${this._collections.length === 0
          ? html`<p class="hint">No collections found.</p>`
          : html`
              <div class="checkbox-grid">
                ${this._collections.map((collection) => {
                  const checked = config.collectionIds.includes(collection.id);
                  return html`
                    <uui-checkbox
                      label=${collection.name}
                      ?checked=${checked}
                      @change=${(event: Event) =>
                        onCollectionChange(collection.id, (event.target as HTMLInputElement).checked)}>
                      ${collection.name}
                    </uui-checkbox>
                  `;
                })}
              </div>
            `}
      </uui-box>

      <uui-box headline="Filter Values">
        <p class="hint">Within each group values are OR. Across groups selection is AND.</p>
        <p class="hint selection-hint">
          Selecting all values in a group still requires the product to have at least one value from that group.
        </p>
        ${this._filterGroups.length === 0
          ? html`<p class="hint">No filter groups found.</p>`
          : html`
              <div class="group-list">
                ${this._filterGroups.map((group) => {
                  const selectedForGroup = config.filterValueGroups.find((x) => x.filterGroupId === group.id);
                  const selectedCount = this._getSelectedFilterCount(config, group.id);
                  const totalCount = (group.filters ?? []).length;
                  const isGroupFullySelected = totalCount > 0 && selectedCount === totalCount;
                  const groupStatus = selectedCount === 0
                    ? `0 of ${totalCount} selected • Group ignored`
                    : `${selectedCount} of ${totalCount} selected • OR in this group`;
                  return html`
                    <section class="group-card">
                      <div class="selection-toolbar selection-toolbar-with-title">
                        <h4>${group.name}</h4>
                        <div class="selection-meta">
                          <span class="selection-count">${groupStatus}</span>
                          <div class="selection-actions">
                            <uui-button
                              compact
                              look="secondary"
                              ?disabled=${isGroupFullySelected}
                              @click=${() => onFilterGroupToggleAll(group.id, true)}>
                              Select all
                            </uui-button>
                            <uui-button
                              compact
                              look="secondary"
                              ?disabled=${selectedCount === 0}
                              @click=${() => onFilterGroupToggleAll(group.id, false)}>
                              Clear
                            </uui-button>
                          </div>
                        </div>
                      </div>
                      <div class="checkbox-grid">
                        ${(group.filters ?? []).map((filter) => {
                          const checked = selectedForGroup?.filterIds.includes(filter.id) ?? false;
                          return html`
                            <uui-checkbox
                              label=${filter.name}
                              ?checked=${checked}
                              @change=${(event: Event) =>
                                onFilterValueChange(group.id, filter.id, (event.target as HTMLInputElement).checked)}>
                              ${filter.name}
                            </uui-checkbox>
                          `;
                        })}
                      </div>
                    </section>
                  `;
                })}
              </div>
            `}
      </uui-box>
      </div>
    `;
  }

  private _renderSelectionTab(): unknown {
    if (!this._feed) return nothing;
    const config = this._feed.filterConfig;
    const selectedWarehouseIds = config.warehouseIds ?? [];
    const warehouseTotal = this._warehouses.length;
    const warehouseSelected = selectedWarehouseIds.length;
    const allWarehousesSelected = warehouseTotal > 0 && warehouseSelected === warehouseTotal;
    const warehouseStatus = warehouseSelected === 0
      ? `0 of ${warehouseTotal} selected • No restriction (all warehouses)`
      : `${warehouseSelected} of ${warehouseTotal} selected • OR logic (any selected warehouse)`;

    return html`
      <uui-box headline="Eligibility, Price &amp; Warehouse Filters">
        <p class="hint">
          Narrow which variants are emitted into this feed based on stock, product type, sale status, store price range, or warehouse assignment.
        </p>
        <div class="grid two-col-grid market-toggle-row">
          <umb-property-layout
            label="Exclude Out-of-Stock Products"
            description="Skip variants whose sellable stock is zero (scoped to the feed's target country when enabled).">
            <uui-toggle
              slot="editor"
              label="Exclude out of stock products"
              ?checked=${config.excludeOutOfStock}
              @change=${(event: Event) => this._setRootFilterField("excludeOutOfStock", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Exclude out of stock products</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Exclude Digital Products"
            description="Skip digital/downloadable products from this feed.">
            <uui-toggle
              slot="editor"
              label="Exclude digital products"
              ?checked=${config.excludeDigitalProducts}
              @change=${(event: Event) => this._setRootFilterField("excludeDigitalProducts", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Exclude digital products</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Exclude Hidden from Search"
            description="Skip products marked as hidden from storefront search/navigation.">
            <uui-toggle
              slot="editor"
              label="Exclude hidden from search"
              ?checked=${config.excludeHiddenFromSearch}
              @change=${(event: Event) => this._setRootFilterField("excludeHiddenFromSearch", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Exclude hidden from search</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Only On-Sale Products"
            description="Only emit variants that currently have a valid sale price lower than their previous price.">
            <uui-toggle
              slot="editor"
              label="Only on sale products"
              ?checked=${config.onlyOnSale}
              @change=${(event: Event) => this._setRootFilterField("onlyOnSale", (event.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Only on sale products</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label="Minimum Price (Store Currency)"
            description="Optional lower bound on variant price in store currency.">
            <uui-input
              slot="editor"
              label="Minimum price"
              type="number"
              min="0"
              step="0.01"
              .value=${config.minPrice == null ? "" : String(config.minPrice)}
              @input=${(event: Event) => {
                const raw = (event.target as HTMLInputElement).value;
                this._setRootFilterField("minPrice", raw === "" ? null : Number(raw));
              }}
              placeholder="No minimum">
            </uui-input>
          </umb-property-layout>

          <umb-property-layout
            label="Maximum Price (Store Currency)"
            description="Optional upper bound on variant price in store currency.">
            <uui-input
              slot="editor"
              label="Maximum price"
              type="number"
              min="0"
              step="0.01"
              .value=${config.maxPrice == null ? "" : String(config.maxPrice)}
              @input=${(event: Event) => {
                const raw = (event.target as HTMLInputElement).value;
                this._setRootFilterField("maxPrice", raw === "" ? null : Number(raw));
              }}
              placeholder="No maximum">
            </uui-input>
          </umb-property-layout>
        </div>

        ${warehouseTotal > 0
          ? html`
              <div class="warehouse-filter-section">
                <h4>Warehouses</h4>
                <div class="selection-toolbar">
                  <div class="selection-meta">
                    <span class="selection-count">${warehouseStatus}</span>
                    <div class="selection-actions">
                      <uui-button
                        compact
                        look="secondary"
                        label="Select all warehouses"
                        ?disabled=${allWarehousesSelected}
                        @click=${() =>
                          this._setRootSelectionIds("warehouseIds", this._warehouses.map((w) => w.id))}>
                        Select all
                      </uui-button>
                      <uui-button
                        compact
                        look="secondary"
                        label="Clear warehouses"
                        ?disabled=${warehouseSelected === 0}
                        @click=${() => this._setRootSelectionIds("warehouseIds", [])}>
                        Clear
                      </uui-button>
                    </div>
                  </div>
                </div>
                <div class="checkbox-grid">
                  ${this._warehouses.map((warehouse) => {
                    const checked = selectedWarehouseIds.includes(warehouse.id);
                    const displayLabel = warehouse.code ? `${warehouse.name} (${warehouse.code})` : warehouse.name;
                    return html`
                      <uui-checkbox
                        label=${displayLabel}
                        ?checked=${checked}
                        @change=${(event: Event) =>
                          this._handleRootSelectionChange("warehouseIds", warehouse.id, (event.target as HTMLInputElement).checked)}>
                        ${displayLabel}
                      </uui-checkbox>
                    `;
                  })}
                </div>
              </div>
            `
          : nothing}
      </uui-box>

      ${this._renderSelectionChecklist(
        this._feed.filterConfig,
        (id, selected) => this._handleRootSelectionChange("productTypeIds", id, selected),
        (id, selected) => this._handleRootSelectionChange("collectionIds", id, selected),
        (groupId, filterId, selected) => this._handleRootFilterValueChange(groupId, filterId, selected),
        (selected) =>
          this._setRootSelectionIds(
            "productTypeIds",
            selected ? this._productTypes.map((productType) => productType.id) : [],
          ),
        (selected) =>
          this._setRootSelectionIds(
            "collectionIds",
            selected ? this._collections.map((collection) => collection.id) : [],
          ),
        (groupId, selected) => this._setRootFilterGroupSelection(groupId, selected),
      )}
    `;
  }

  private _renderManualPromotion(promotion: ProductFeedManualPromotionDto, index: number): unknown {
    return html`
      <uui-box headline=${promotion.name?.trim() ? promotion.name : `Manual Promotion ${index + 1}`}>
        <div class="promotion-actions">
          <uui-button look="secondary" color="danger" compact @click=${() => this._removeManualPromotion(index)}>
            Remove
          </uui-button>
        </div>

        ${this._validationErrors[`promotionName-${index}`]
          ? html`<p class="error-message">${this._validationErrors[`promotionName-${index}`]}</p>`
          : nothing}

        ${this._validationErrors[`promotionId-${index}`]
          ? html`<p class="error-message">${this._validationErrors[`promotionId-${index}`]}</p>`
          : nothing}

        ${this._validationErrors[`promotionCoupon-${index}`]
          ? html`<p class="error-message">${this._validationErrors[`promotionCoupon-${index}`]}</p>`
          : nothing}

        ${this._validationErrors[`promotionValue-${index}`]
          ? html`<p class="error-message">${this._validationErrors[`promotionValue-${index}`]}</p>`
          : nothing}

        <div class="grid promotion-grid">
          <umb-property-layout label="Promotion ID" ?mandatory=${true}>
            <uui-input
              slot="editor"
              .value=${promotion.promotionId}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  promotionId: (event.target as HTMLInputElement).value,
                }))}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Name" ?mandatory=${true}>
            <uui-input
              slot="editor"
              .value=${promotion.name}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  name: (event.target as HTMLInputElement).value,
                }))}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Priority">
            <uui-input
              slot="editor"
              type="number"
              .value=${String(promotion.priority ?? 1000)}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  priority: parseInt((event.target as HTMLInputElement).value || "1000", 10),
                }))}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Description">
            <uui-textarea
              slot="editor"
              label="Promotion description"
              .value=${promotion.description ?? ""}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  description: (event.target as HTMLTextAreaElement).value || null,
                }))}>
            </uui-textarea>
          </umb-property-layout>

          <umb-property-layout label="Requires Coupon">
            <uui-toggle
              slot="editor"
              label="Requires coupon code"
              ?checked=${promotion.requiresCouponCode}
              @change=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  requiresCouponCode: (event.target as HTMLInputElement).checked,
                  couponCode: (event.target as HTMLInputElement).checked ? item.couponCode : null,
                }))}>
              Requires coupon code
            </uui-toggle>
          </umb-property-layout>

          ${promotion.requiresCouponCode
            ? html`
                <umb-property-layout label="Coupon Code" ?mandatory=${true}>
                  <uui-input
                    slot="editor"
                    .value=${promotion.couponCode ?? ""}
                    @input=${(event: Event) =>
                      this._updateManualPromotion(index, (item) => ({
                        ...item,
                        couponCode: (event.target as HTMLInputElement).value || null,
                      }))}>
                  </uui-input>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout label="Starts At (UTC)">
            <input
              slot="editor"
              type="datetime-local"
              .value=${this._toDateTimeLocal(promotion.startsAtUtc)}
              @change=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  startsAtUtc: this._fromDateTimeLocal((event.target as HTMLInputElement).value),
                }))}>
          </umb-property-layout>

          <umb-property-layout label="Ends At (UTC)">
            <input
              slot="editor"
              type="datetime-local"
              .value=${this._toDateTimeLocal(promotion.endsAtUtc)}
              @change=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  endsAtUtc: this._fromDateTimeLocal((event.target as HTMLInputElement).value),
                }))}>
          </umb-property-layout>

          <umb-property-layout label="Percent Off">
            <uui-input
              slot="editor"
              type="number"
              min="0"
              max="100"
              step="0.01"
              .value=${promotion.percentOff == null ? "" : String(promotion.percentOff)}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  percentOff: (event.target as HTMLInputElement).value
                    ? Number((event.target as HTMLInputElement).value)
                    : null,
                }))}>
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Amount Off">
            <uui-input
              slot="editor"
              type="number"
              min="0"
              step="0.01"
              .value=${promotion.amountOff == null ? "" : String(promotion.amountOff)}
              @input=${(event: Event) =>
                this._updateManualPromotion(index, (item) => ({
                  ...item,
                  amountOff: (event.target as HTMLInputElement).value
                    ? Number((event.target as HTMLInputElement).value)
                    : null,
                }))}>
            </uui-input>
          </umb-property-layout>
        </div>

        <div class="promotion-filter-section">
          <h4>Promotion Filters</h4>
          ${this._renderSelectionChecklist(
            promotion.filterConfig,
            (id, selected) => this._handleManualPromotionSelectionChange(index, "productTypeIds", id, selected),
            (id, selected) => this._handleManualPromotionSelectionChange(index, "collectionIds", id, selected),
            (groupId, filterId, selected) =>
              this._handleManualPromotionFilterValueChange(index, groupId, filterId, selected),
            (selected) =>
              this._setManualPromotionSelectionIds(
                index,
                "productTypeIds",
                selected ? this._productTypes.map((productType) => productType.id) : [],
              ),
            (selected) =>
              this._setManualPromotionSelectionIds(
                index,
                "collectionIds",
                selected ? this._collections.map((collection) => collection.id) : [],
              ),
            (groupId, selected) => this._setManualPromotionFilterGroupSelection(index, groupId, selected),
          )}
        </div>
      </uui-box>
    `;
  }

  private _renderPromotionsTab(): unknown {
    if (!this._feed) return nothing;

    return html`
      <uui-box headline="Automatic Promotions">
        <p class="hint">
          Discount promotions are generated automatically from eligible discounts with <code>showInFeed=true</code>.
          Use manual promotions below for feed-specific campaigns.
        </p>
      </uui-box>

      <uui-box headline="Manual Promotions">
        <div class="promotion-actions">
          <uui-button look="secondary" label="Add manual promotion" @click=${this._addManualPromotion}>
            <uui-icon name="icon-add"></uui-icon>
            Add Manual Promotion
          </uui-button>
        </div>
      </uui-box>

      ${this._feed.manualPromotions.length === 0
        ? html`
            <merchello-empty-state
              icon="icon-megaphone"
              headline="No manual promotions"
              message="Add a promotion if you need feed-specific campaigns beyond auto-exported discounts.">
            </merchello-empty-state>
          `
        : html`${this._feed.manualPromotions.map((promotion, index) => this._renderManualPromotion(promotion, index))}`}
    `;
  }

  private _renderResolverOptions(selectedAlias: string | null): Array<{ name: string; value: string; selected: boolean }> {
    const normalizedSelectedAlias = selectedAlias?.trim().toLowerCase() ?? "";
    return [
      {
        name: "Select resolver...",
        value: "",
        selected: !selectedAlias,
      },
      ...this._resolvers.map((resolver) => {
        const displayName = resolver.displayName?.trim() || resolver.alias;
        const showAlias = displayName.toLowerCase() !== resolver.alias.trim().toLowerCase();
        return {
          name: showAlias ? `${displayName} (${resolver.alias})` : displayName,
          value: resolver.alias,
          selected: resolver.alias.trim().toLowerCase() === normalizedSelectedAlias,
        };
      }),
    ];
  }

  private _renderSourceOptions(selectedSourceType: string): Array<{ name: string; value: string; selected: boolean }> {
    return [
      { name: "Static", value: "static", selected: selectedSourceType !== "resolver" },
      { name: "Resolver", value: "resolver", selected: selectedSourceType === "resolver" },
    ];
  }

  private _renderCustomLabelsTab(): unknown {
    if (!this._feed) return nothing;
    const channelDescriptor = this._getActiveChannelDescriptor();
    const isOpenAi = this._isOpenAiChannel();
    const supportsCustomKeys = channelDescriptor?.customLabelsSupportCustomKeys ?? isOpenAi;
    const headline = channelDescriptor?.customLabelsTitle || (isOpenAi ? "Ads Metadata (ads_metadata)" : "Custom Labels (0-4)");
    const description = channelDescriptor?.customLabelsDescription || (isOpenAi
      ? "Configure up to 5 key/value entries serialized into OpenAI's ads_metadata JSON object for ChatGPT Ads segmentation (e.g. best_seller, margin_tier, price_tier)."
      : "Configure each Google custom label slot (custom_label_0 to custom_label_4) with a static value or dynamic resolver.");

    return html`
      <uui-box headline=${headline}>
        <p class="hint">${description}</p>
        <p class="hint">
          Resolver values are computed per product when the feed is generated (sales-based resolvers like <code>best-sellers</code> and <code>sales-rank</code> preload once per run).
        </p>
        ${isOpenAi && !this._feed.options.openAi.includeAdsMetadata
          ? html`
              <div class="error-inline">
                <uui-icon name="icon-alert"></uui-icon>
                <span>
                  "Emit ads_metadata from Custom Labels" is currently disabled on the General tab. Enable it there to include these values in the generated OpenAI feed.
                </span>
              </div>
            `
          : nothing}
      </uui-box>

      ${this._feed.customLabels.map((label) => {
        const error = this._validationErrors[`customLabel-${label.slot}`];
        const argsError = this._customLabelArgsErrors[label.slot];
        const argsText = this._customLabelArgsText[label.slot] ?? "{}";
        const isResolverSource = label.sourceType === "resolver";
        const hasSelectedResolver = isResolverSource && !!label.resolverAlias?.trim();
        const resolverSupportsArgs = isResolverSource && this._resolverSupportsArgs(label.resolverAlias);
        const resolverHelpText = this._getResolverHelpText(label.resolverAlias);
        const resolverArgsHelp = this._getResolverArgsHelpText(label.resolverAlias);
        const resolverArgsExample = this._getResolverArgsExample(label.resolverAlias);
        const resolvedKey = label.key?.trim() || `custom_label_${label.slot}`;
        const slotHeadline = supportsCustomKeys
          ? `Slot ${label.slot} — ads_metadata["${resolvedKey}"]`
          : `Custom Label ${label.slot} (g:custom_label_${label.slot})`;

        return html`
          <uui-box headline=${slotHeadline}>
            ${error ? html`<p class="error-message">${error}</p>` : nothing}

            <div class="grid two-col-grid">
              ${supportsCustomKeys
                ? html`
                    <umb-property-layout
                      class="full-row"
                      label="Metadata Key (ads_metadata)"
                      description="JSON property key emitted inside ads_metadata. Leave blank to default to custom_label_${label.slot}.">
                      <uui-input
                        slot="editor"
                        label="Ads metadata key"
                        .value=${label.key ?? ""}
                        maxlength="64"
                        placeholder=${`custom_label_${label.slot} (e.g. best_seller, margin_tier)`}
                        @input=${(event: Event) =>
                          this._updateCustomLabel(label.slot, (item) => ({
                            ...item,
                            key: (event.target as HTMLInputElement).value || null,
                          }))}>
                      </uui-input>
                    </umb-property-layout>
                  `
                : nothing}

              <umb-property-layout label="Source Type">
                <uui-select
                  slot="editor"
                  label="Source Type"
                  .options=${this._renderSourceOptions(label.sourceType)}
                  @change=${(event: Event) =>
                    this._updateCustomLabel(label.slot, (item) => ({
                      ...item,
                      sourceType: (event.target as HTMLSelectElement).value || "static",
                    }))}>
                </uui-select>
              </umb-property-layout>

              ${isResolverSource
                ? html`
                    <umb-property-layout label="Resolver" ?mandatory=${true}>
                      <uui-select
                        slot="editor"
                        label="Resolver"
                        .options=${this._renderResolverOptions(label.resolverAlias)}
                        @change=${(event: Event) =>
                          this._updateCustomLabel(label.slot, (item) => ({
                            ...item,
                            resolverAlias: (event.target as HTMLSelectElement).value || null,
                          }))}>
                      </uui-select>
                    </umb-property-layout>
                  `
                : html`
                    <umb-property-layout label="Static Value">
                      <uui-input
                        slot="editor"
                        label="Static value"
                        .value=${label.staticValue ?? ""}
                        @input=${(event: Event) =>
                          this._updateCustomLabel(label.slot, (item) => ({
                            ...item,
                            staticValue: (event.target as HTMLInputElement).value || null,
                          }))}>
                      </uui-input>
                    </umb-property-layout>
                  `}

              <div class="resolver-panel full-row">
                ${isResolverSource
                  ? html`
                      ${hasSelectedResolver
                        ? html`<p class="hint resolver-help">${resolverHelpText}</p>`
                        : html`<p class="hint">Select a resolver to view details.</p>`}

                      ${hasSelectedResolver && resolverSupportsArgs
                        ? html`
                            <umb-property-layout label="Resolver Parameters (JSON)" class="full-row">
                              <uui-textarea
                                slot="editor"
                                label="Custom label resolver parameters"
                                .value=${argsText}
                                ?invalid=${!!argsError}
                                @input=${(event: Event) =>
                                  this._handleCustomLabelArgsInput(label.slot, (event.target as HTMLTextAreaElement).value)}>
                              </uui-textarea>
                              ${argsError
                                ? html`<p class="error-message">${argsError}</p>`
                                : html`
                                    <p class="hint">${resolverArgsHelp}</p>
                                    <p class="hint">Example: <code>${resolverArgsExample}</code></p>
                                  `}
                            </umb-property-layout>
                          `
                        : nothing}

                      ${hasSelectedResolver && !resolverSupportsArgs
                        ? html`<p class="hint resolver-no-args">This resolver does not take parameters.</p>`
                        : nothing}
                    `
                  : html`<p class="hint">Static mode: this value is used for every product in this feed.</p>`}
              </div>
            </div>
          </uui-box>
        `;
      })}
    `;
  }

  private _setCustomAttributeMode(index: number, isCustom: boolean): void {
    const next = [...this._customAttributeModes];
    next[index] = isCustom;
    this._customAttributeModes = next;
  }

  private _renderCustomFieldsTab(): unknown {
    if (!this._feed) return nothing;
    const isOpenAi = this._isOpenAiChannel();
    const allowedAttributes = this._getAllowedAttributesForChannel();
    const allowArbitrary = isOpenAi && this._feed.options.openAi.allowCustomAttributes;

    return html`
      <uui-box headline="Custom Fields">
        <div class="promotion-actions">
          <uui-button look="secondary" label="Add custom field" @click=${this._addCustomField}>
            <uui-icon name="icon-add"></uui-icon>
            Add Custom Field
          </uui-button>
        </div>
        <p class="hint">
          ${isOpenAi
            ? "Map additional OpenAI Commerce attributes (such as material, color, size, age_group, gender, video_link, q_and_a, product_review_count) or custom merchant keys."
            : "Map any supported Google Merchant Center attribute (such as product_highlight, product_detail, color, size, material, age_group, gender, shipping_label, and more). Overrides take precedence without creating duplicate XML elements."}
        </p>
        <p class="hint">
          Resolver-based fields are calculated per product at generation time, while static fields apply to every product.
        </p>
      </uui-box>

      ${this._feed.customFields.length === 0
        ? html`
            <merchello-empty-state
              icon="icon-add"
              headline="No custom fields"
              message=${isOpenAi
                ? "Add custom attributes to enrich your OpenAI product feed."
                : "Add custom attributes for additional Google Merchant Center feed fields."}>
            </merchello-empty-state>
          `
        : html`
            ${this._feed.customFields.map((field, index) => {
              const fieldError = this._validationErrors[`customField-${index}`];
              const resolverError = this._validationErrors[`customFieldResolver-${index}`];
              const argsError = this._customFieldArgsErrors[index];
              const argsText = this._customFieldArgsText[index] ?? "{}";
              const isResolverSource = field.sourceType === "resolver";
              const hasSelectedResolver = isResolverSource && !!field.resolverAlias?.trim();
              const resolverSupportsArgs = isResolverSource && this._resolverSupportsArgs(field.resolverAlias);
              const resolverHelpText = this._getResolverHelpText(field.resolverAlias);
              const resolverArgsHelp = this._getResolverArgsHelpText(field.resolverAlias);
              const resolverArgsExample = this._getResolverArgsExample(field.resolverAlias);
              const descriptor = this._getAttributeDescriptor(field.attribute);
              const normalizedAttr = field.attribute.trim().toLowerCase().replace(/[\s-]+/g, "_");
              const isCustomMode =
                this._customAttributeModes[index] === true ||
                (normalizedAttr.length > 0 && !descriptor && allowedAttributes.length > 0);
              const isRepeatable = descriptor?.isRepeatable ?? false;

              const attributeOptions = [
                {
                  name: "Select attribute...",
                  value: "",
                  selected: !isCustomMode && !descriptor,
                },
                ...allowedAttributes.map((attr) => ({
                  name: `${attr.name} — ${attr.category}${attr.isRepeatable ? " [repeatable]" : ""}`,
                  value: attr.name,
                  selected: !isCustomMode && descriptor?.name === attr.name,
                })),
                ...(allowArbitrary || isCustomMode
                  ? [{
                      name: "Custom attribute key...",
                      value: "__custom__",
                      selected: isCustomMode,
                    }]
                  : []),
              ];

              return html`
                <uui-box headline=${field.attribute ? field.attribute : `Custom Field ${index + 1}`}>
                  <div class="promotion-actions">
                    <uui-button look="secondary" color="danger" compact label="Remove custom field" @click=${() => this._removeCustomField(index)}>
                      Remove
                    </uui-button>
                  </div>

                  ${fieldError ? html`<p class="error-message">${fieldError}</p>` : nothing}
                  ${resolverError ? html`<p class="error-message">${resolverError}</p>` : nothing}

                  <div class="grid two-col-grid">
                    <umb-property-layout
                      label="Attribute"
                      description=${descriptor?.description ?? (isOpenAi ? "Choose a standard OpenAI attribute or a custom key." : "Choose a Google Merchant Center attribute.")}
                      ?mandatory=${true}>
                      ${allowedAttributes.length > 0
                        ? html`
                            <div slot="editor" class="attribute-editor">
                              <uui-select
                                label="Feed attribute"
                                .options=${attributeOptions}
                                @change=${(event: Event) => {
                                  const selected = (event.target as HTMLSelectElement).value;
                                  if (selected === "__custom__") {
                                    this._setCustomAttributeMode(index, true);
                                    if (descriptor) {
                                      this._updateCustomField(index, (item) => ({ ...item, attribute: "" }));
                                    }
                                    return;
                                  }
                                  this._setCustomAttributeMode(index, false);
                                  this._updateCustomField(index, (item) => ({ ...item, attribute: selected }));
                                }}>
                              </uui-select>
                              ${isCustomMode
                                ? html`
                                    <uui-input
                                      label="Custom attribute key"
                                      .value=${field.attribute}
                                      @input=${(event: Event) =>
                                        this._updateCustomField(index, (item) => ({
                                          ...item,
                                          attribute: (event.target as HTMLInputElement).value,
                                        }))}
                                      placeholder="e.g. sustainability_rating">
                                    </uui-input>
                                  `
                                : nothing}
                              ${isRepeatable
                                ? html`
                                    <p class="hint">
                                      Repeatable attribute: separate multiple values with newlines or use a multi-value resolver (e.g. <code>product-highlights</code>).
                                      ${descriptor?.name === "product_detail"
                                        ? " Format each line as Section:Attribute:Value."
                                        : ""}
                                    </p>
                                  `
                                : nothing}
                            </div>
                          `
                        : html`
                            <uui-input
                              slot="editor"
                              label="Attribute"
                              .value=${field.attribute}
                              @input=${(event: Event) =>
                                this._updateCustomField(index, (item) => ({
                                  ...item,
                                  attribute: (event.target as HTMLInputElement).value,
                                }))}
                              placeholder=${isOpenAi ? "e.g. material" : "e.g. product_highlight"}>
                            </uui-input>
                          `}
                    </umb-property-layout>

                    <umb-property-layout label="Source Type">
                      <uui-select
                        slot="editor"
                        label="Source Type"
                        .options=${this._renderSourceOptions(field.sourceType)}
                        @change=${(event: Event) =>
                          this._updateCustomField(index, (item) => ({
                            ...item,
                            sourceType: (event.target as HTMLSelectElement).value || "static",
                          }))}>
                      </uui-select>
                    </umb-property-layout>

                    ${isResolverSource
                      ? html`
                          <umb-property-layout label="Resolver" ?mandatory=${true}>
                            <uui-select
                              slot="editor"
                              label="Resolver"
                              .options=${this._renderResolverOptions(field.resolverAlias)}
                              @change=${(event: Event) =>
                                this._updateCustomField(index, (item) => ({
                                  ...item,
                                  resolverAlias: (event.target as HTMLSelectElement).value || null,
                                }))}>
                            </uui-select>
                          </umb-property-layout>
                        `
                      : html`
                          <umb-property-layout label="Static Value">
                            ${isRepeatable
                              ? html`
                                  <uui-textarea
                                    slot="editor"
                                    label="Static value (one entry per line)"
                                    .value=${field.staticValue ?? ""}
                                    @input=${(event: Event) =>
                                      this._updateCustomField(index, (item) => ({
                                        ...item,
                                        staticValue: (event.target as HTMLTextAreaElement).value || null,
                                      }))}>
                                  </uui-textarea>
                                `
                              : html`
                                  <uui-input
                                    slot="editor"
                                    label="Static value"
                                    .value=${field.staticValue ?? ""}
                                    @input=${(event: Event) =>
                                      this._updateCustomField(index, (item) => ({
                                        ...item,
                                        staticValue: (event.target as HTMLInputElement).value || null,
                                      }))}>
                                  </uui-input>
                                `}
                          </umb-property-layout>
                        `}

                    <div class="resolver-panel">
                      ${isResolverSource
                        ? html`
                            ${hasSelectedResolver
                              ? html`<p class="hint resolver-help">${resolverHelpText}</p>`
                              : html`<p class="hint">Select a resolver to view details.</p>`}
                            ${hasSelectedResolver && resolverSupportsArgs
                              ? html`<p class="hint">This resolver supports parameters. Configure them below.</p>`
                              : nothing}

                            ${hasSelectedResolver && !resolverSupportsArgs
                              ? html`<p class="hint resolver-no-args">This resolver does not take parameters.</p>`
                              : nothing}
                          `
                        : html`<p class="hint">Static mode: this value is used for every product in this feed.</p>`}
                    </div>

                    ${hasSelectedResolver && resolverSupportsArgs
                      ? html`
                          <umb-property-layout label="Resolver Parameters (JSON)" class="full-row">
                            <uui-textarea
                              slot="editor"
                              label="Custom field resolver parameters"
                              .value=${argsText}
                              ?invalid=${!!argsError}
                              @input=${(event: Event) =>
                                this._handleCustomFieldArgsInput(index, (event.target as HTMLTextAreaElement).value)}>
                            </uui-textarea>
                            ${argsError
                              ? html`<p class="error-message">${argsError}</p>`
                              : html`
                                  <p class="hint">${resolverArgsHelp}</p>
                                  <p class="hint">Example: <code>${resolverArgsExample}</code></p>
                                `}
                          </umb-property-layout>
                        `
                      : nothing}
                  </div>
                </uui-box>
              `;
            })}
          `}
    `;
  }

  private _renderPreviewTab(): unknown {
    if (!this._feed) return nothing;
    const supportsPromotions = this._supportsPromotions();

    if (this._isNew || !this._feed.id) {
      return html`
        <uui-box headline="Preview">
          <p class="hint">Save this feed first, then preview diagnostics and validate generated output.</p>
        </uui-box>
      `;
    }

    return html`
      <uui-box headline="Preview &amp; Diagnostics">
        <div class="promotion-actions">
          <uui-button look="secondary" label="Refresh preview" ?disabled=${this._isPreviewLoading} @click=${this._handlePreview}>
            ${this._isPreviewLoading ? "Loading preview..." : "Refresh Preview"}
          </uui-button>
          <uui-button look="secondary" label="Validate feed" @click=${this._openValidationModal}>
            Validate Feed
          </uui-button>
          <uui-button look="secondary" label="Rebuild feed now" ?disabled=${this._isRebuilding} @click=${this._handleRebuild}>
            ${this._isRebuilding ? "Rebuilding..." : "Rebuild Now"}
          </uui-button>
        </div>

        ${this._preview
          ? html`
              <div class="status-grid">
                <div>
                  <strong>Products:</strong>
                  <span>${this._preview.productItemCount}</span>
                </div>
                ${supportsPromotions
                  ? html`
                      <div>
                        <strong>Promotions:</strong>
                        <span>${this._preview.promotionCount}</span>
                      </div>
                    `
                  : nothing}
                <div>
                  <strong>Warnings:</strong>
                  <span>${this._preview.warnings.length}</span>
                </div>
              </div>

              ${this._preview.error
                ? html`
                    <div class="error-inline">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._preview.error}</span>
                    </div>
                  `
                : nothing}

              ${this._preview.warnings.length > 0
                ? html`
                    <h4>Warnings</h4>
                    <ul class="bullet-list">
                      ${this._preview.warnings.map((warning) => html`<li>${warning}</li>`)}
                    </ul>
                  `
                : html`<p class="hint">No warnings in the current preview.</p>`}

              ${this._preview.sampleProductIds.length > 0
                ? html`
                    <h4>Sample Product IDs</h4>
                    <ul class="bullet-list mono">
                      ${this._preview.sampleProductIds.map((id) => html`<li>${id}</li>`)}
                    </ul>
                  `
                : nothing}
            `
          : html`<p class="hint">Run preview to inspect generated output and warnings.</p>`}
      </uui-box>

      ${this._lastRebuild
        ? html`
            <uui-box headline="Last Rebuild Result">
              <div class="status-grid">
                <div>
                  <strong>Status:</strong>
                  <uui-tag color=${this._lastRebuild.success ? "positive" : "danger"}>
                    ${this._lastRebuild.success ? "Success" : "Failed"}
                  </uui-tag>
                </div>
                <div>
                  <strong>Generated:</strong>
                  <span>${formatRelativeDate(this._lastRebuild.generatedAtUtc)}</span>
                </div>
                <div>
                  <strong>Warnings:</strong>
                  <span>${this._lastRebuild.warningCount}</span>
                </div>
              </div>

              ${this._lastRebuild.error
                ? html`
                    <div class="error-inline">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._lastRebuild.error}</span>
                    </div>
                  `
                : nothing}

              ${this._lastRebuild.warnings.length > 0
                ? html`
                    <ul class="bullet-list">
                      ${this._lastRebuild.warnings.map((warning) => html`<li>${warning}</li>`)}
                    </ul>
                  `
                : nothing}
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderActiveTab(): unknown {
    const activeTab = this._getActiveTab();

    if (activeTab === "selection") return this._renderSelectionTab();
    if (activeTab === "promotions" && this._supportsPromotions()) return this._renderPromotionsTab();
    if (activeTab === "custom-labels") return this._renderCustomLabelsTab();
    if (activeTab === "custom-fields") return this._renderCustomFieldsTab();
    if (activeTab === "preview") return this._renderPreviewTab();
    return this._renderGeneralTab();
  }

  private _renderTabs(): unknown {
    const activeTab = this._getActiveTab();
    const supportsPromotions = this._supportsPromotions();
    const customLabelsTabLabel = this._isOpenAiChannel() ? "Ads Metadata" : "Custom Labels";
    return html`
      <uui-tab-group slot="header">
        <uui-tab label="General" href=${this._getTabHref("general")} ?active=${activeTab === "general" || (activeTab === "promotions" && !supportsPromotions)}>
          General
        </uui-tab>
        <uui-tab label="Selection" href=${this._getTabHref("selection")} ?active=${activeTab === "selection"}>
          Selection
        </uui-tab>
        ${supportsPromotions
          ? html`
              <uui-tab label="Promotions" href=${this._getTabHref("promotions")} ?active=${activeTab === "promotions"}>
                Promotions
              </uui-tab>
            `
          : nothing}
        <uui-tab label=${customLabelsTabLabel} href=${this._getTabHref("custom-labels")} ?active=${activeTab === "custom-labels"}>
          ${customLabelsTabLabel}
        </uui-tab>
        <uui-tab label="Custom Fields" href=${this._getTabHref("custom-fields")} ?active=${activeTab === "custom-fields"}>
          Custom Fields
        </uui-tab>
        <uui-tab label="Preview" href=${this._getTabHref("preview")} ?active=${activeTab === "preview"}>
          Preview
        </uui-tab>
      </uui-tab-group>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout>
          <div class="loading">
            <uui-loader></uui-loader>
          </div>
        </umb-body-layout>
      `;
    }

    if (this._loadError) {
      return html`
        <umb-body-layout>
          <merchello-empty-state
            icon="icon-alert"
            headline="Unable to load product feed"
            message=${this._loadError}>
            <uui-button slot="actions" look="secondary" label="Back to Feeds" href=${getProductFeedsListHref()}>
              Back to Feeds
            </uui-button>
          </merchello-empty-state>
        </umb-body-layout>
      `;
    }

    if (!this._feed) {
      return html`
        <umb-body-layout>
          <merchello-empty-state
            icon="icon-rss"
            headline="Feed not found"
            message="The requested feed could not be loaded.">
            <uui-button slot="actions" look="secondary" label="Back to Feeds" href=${getProductFeedsListHref()}>
              Back to Feeds
            </uui-button>
          </merchello-empty-state>
        </umb-body-layout>
      `;
    }

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <uui-button slot="header" compact href=${getProductFeedsListHref()} label="Back" class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-rss"></umb-icon>
          <uui-input
            id="name-input"
            label="Feed Name"
            .value=${this._feed.name}
            ?required=${true}
            ?invalid=${!!this._validationErrors.name}
            @input=${(event: Event) => this._handleNameInput((event.target as HTMLInputElement).value)}
            placeholder=${this._isNew ? "Enter feed name..." : "Feed name"}>
          </uui-input>
          <uui-tag color="default">
            ${this._isOpenAiChannel() ? "OpenAI" : "Google"}
          </uui-tag>
          <uui-tag color="default">
            ${(this._feed.format || "xml").toUpperCase()}
          </uui-tag>
          <uui-tag color=${this._feed.isEnabled ? "positive" : "default"}>
            ${this._feed.isEnabled ? "Enabled" : "Disabled"}
          </uui-tag>
        </div>

        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <div class="tab-content">
            ${this._renderErrors()}
            ${this._renderActiveTab()}
          </div>
        </umb-body-layout>

        <umb-footer-layout slot="footer">
          ${!this._isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete)
            ? html`
                <uui-button
                  slot="actions"
                  look="secondary"
                  color="danger"
                  label="Delete feed"
                  @click=${this._handleDelete}>
                  Delete
                </uui-button>
              `
            : nothing}

          ${!this._isNew
            ? html`
                <uui-button
                  slot="actions"
                  look="secondary"
                  label="Validate feed"
                  @click=${this._openValidationModal}>
                  Validate
                </uui-button>
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label="Rebuild feed now"
                        ?disabled=${this._isRebuilding}
                        @click=${this._handleRebuild}>
                        ${this._isRebuilding ? "Rebuilding..." : "Rebuild Now"}
                      </uui-button>
                    `
                  : nothing}
              `
            : nothing}

          ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
            ? html`
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label=${this._isNew ? "Create feed" : "Save changes"}
                  ?disabled=${this._isSaving}
                  @click=${this._handleSave}>
                  ${this._isSaving
                    ? this._isNew ? "Creating..." : "Saving..."
                    : this._isNew ? "Create Feed" : "Save Changes"}
                </uui-button>
              `
            : nothing}
        </umb-footer-layout>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
      --uui-tab-background: var(--uui-color-surface);
    }

    .back-button {
      margin-right: var(--uui-size-space-2);
    }

    #header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      padding: var(--uui-size-space-4) 0;
    }

    #header umb-icon {
      font-size: 24px;
      color: var(--uui-color-text-alt);
    }

    #name-input {
      flex: 1;
      --uui-input-border-color: transparent;
      --uui-input-background-color: transparent;
      font-size: var(--uui-type-h5-size);
      font-weight: 700;
    }

    #name-input:hover,
    #name-input:focus-within {
      --uui-input-border-color: var(--uui-color-border);
      --uui-input-background-color: var(--uui-color-surface);
    }

    umb-router-slot {
      display: none;
    }

    .loading {
      display: flex;
      justify-content: center;
      align-items: center;
      min-height: 320px;
    }

    .tab-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      padding: var(--uui-size-layout-1);
    }

    uui-tab-group {
      --uui-tab-divider: var(--uui-color-border);
      width: 100%;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    .form-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .full-row {
      width: 100%;
    }

    .grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .grid > .full-row {
      grid-column: 1 / -1;
    }

    .two-col-grid {
      grid-template-columns: repeat(2, minmax(0, 1fr));
      align-items: start;
    }

    .two-col-grid > umb-property-layout,
    .two-col-grid > .resolver-panel {
      width: 100%;
      min-width: 0;
    }

    .market-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
      gap: var(--uui-size-space-4);
      margin-top: var(--uui-size-space-4);
    }

    .market-toggle-row {
      margin-top: var(--uui-size-space-4);
    }

    .status-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .status-grid div {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      align-items: flex-start;
    }

    .warning-tag {
      --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
      --uui-color-warning-contrast: #fff;
    }

    .error-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: flex-start;
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      border: 1px solid color-mix(in srgb, var(--uui-color-danger) 35%, var(--uui-color-surface));
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .error-banner ul {
      margin: var(--uui-size-space-2) 0 0;
      padding-left: 20px;
    }

    .error-inline {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
      color: var(--uui-color-danger-emphasis);
      margin-top: var(--uui-size-space-3);
    }

    .error-message {
      margin: 0 0 var(--uui-size-space-2);
      color: var(--uui-color-danger-emphasis);
      font-size: var(--uui-type-small-size);
    }

    .hint {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      margin: var(--uui-size-space-2) 0 0;
    }

    .promotion-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .promotion-actions uui-button uui-icon {
      margin-right: var(--uui-size-space-1);
    }

    .url-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .url-row uui-input {
      flex: 1;
    }

    .selection-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .query-builder {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .query-builder-header {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .query-english {
      margin: 0;
      color: var(--uui-color-text);
    }

    .query-expression {
      display: block;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      font-family: var(--uui-font-monospace);
      background: color-mix(in srgb, var(--uui-color-surface) 96%, var(--uui-color-border) 4%);
      white-space: pre-wrap;
      word-break: break-word;
    }

    .query-groups {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-3);
    }

    .query-group {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      background: color-mix(in srgb, var(--uui-color-surface) 97%, var(--uui-color-border) 3%);
    }

    .query-group.full-width {
      grid-column: 1 / -1;
    }

    .query-tag-list {
      display: flex;
      gap: var(--uui-size-space-1);
      flex-wrap: wrap;
    }

    .query-filter-groups {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .query-filter-group {
      border: 1px dashed var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-2);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .query-filter-group-name {
      font-weight: 600;
      color: var(--uui-color-text-alt);
    }

    .checkbox-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      column-gap: var(--uui-size-space-4);
      row-gap: var(--uui-size-space-2);
    }

    .selection-toolbar {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      padding-bottom: var(--uui-size-space-2);
      border-bottom: 1px solid var(--uui-color-border);
      flex-wrap: wrap;
    }

    .selection-toolbar-with-title {
      justify-content: space-between;
    }

    .selection-meta {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .selection-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .selection-count {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .group-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      margin-top: var(--uui-size-space-2);
    }

    .group-card {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-surface) 95%, var(--uui-color-border) 5%);
    }

    .group-card h4 {
      margin: 0;
      font-size: var(--uui-type-default-size);
    }

    .selection-hint {
      margin: 0 0 var(--uui-size-space-3);
    }

    .resolver-help {
      margin: 0;
    }

    .warehouse-filter-section {
      margin-top: var(--uui-size-space-5);
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    .warehouse-filter-section h4 {
      margin: 0 0 var(--uui-size-space-2);
      font-size: var(--uui-type-default-size);
    }

    .attribute-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      width: 100%;
    }

    .resolver-panel {
      box-sizing: border-box;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      min-height: 64px;
      background: color-mix(in srgb, var(--uui-color-surface) 92%, var(--uui-color-border) 8%);
    }

    .resolver-no-args {
      margin: 0;
    }

    uui-input,
    uui-select,
    uui-textarea {
      width: 100%;
    }

    .promotion-filter-section {
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    .promotion-filter-section h4 {
      margin: 0 0 var(--uui-size-space-3);
    }

    .promotion-grid {
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-4);
    }

    .promotion-grid > .full-row {
      grid-column: 1 / -1;
    }

    .bullet-list {
      margin: var(--uui-size-space-2) 0 0;
      padding-left: 20px;
    }

    .bullet-list.mono {
      font-family: var(--uui-font-monospace);
      font-size: var(--uui-type-small-size);
    }

    input[type="datetime-local"] {
      width: 100%;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-default-size);
      box-sizing: border-box;
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
    }

    @media (max-width: 900px) {
      .tab-content {
        padding: var(--uui-size-space-4);
      }

      .url-row {
        flex-direction: column;
        align-items: stretch;
      }

      .checkbox-grid {
        grid-template-columns: 1fr;
      }

      .promotion-grid {
        grid-template-columns: 1fr;
      }

      .query-groups {
        grid-template-columns: 1fr;
      }

      .two-col-grid {
        grid-template-columns: 1fr;
      }
    }
  `;
}

export default MerchelloProductFeedDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-feed-detail": MerchelloProductFeedDetailElement;
  }
}
