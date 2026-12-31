import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { StoreConfigurationDto } from "@settings/types/store-configuration.types.js";

const navigationMocks = vi.hoisted(() => ({
  getDiscountsListHref: vi.fn(() => "#/discounts"),
  getEmailsListHref: vi.fn(() => "#/emails"),
  getInventoryWaitlistHref: vi.fn(() => "#/inventory/waitlist"),
  getOverviewDashboardHref: vi.fn(() => "#/overview"),
  getProvidersViewHref: vi.fn((view: string) => `#/providers/${view}`),
  getStoresListHref: vi.fn(() => "#/stores"),
  navigateToProviders: vi.fn(),
  navigateToStoreSettings: vi.fn(),
}));

const apiMocks = vi.hoisted(() => ({
  getStoreConfiguration: vi.fn(),
  changeStoreConfiguration: vi.fn(),
  getDescriptionEditorSettings: vi.fn(),
  getCountries: vi.fn(),
  getCurrencies: vi.fn(),
  getEmailSmtpStatus: vi.fn(),
  switchStoreMode: vi.fn(),
  getMcpProposal: vi.fn(),
}));

const activeStoreMocks = vi.hoisted(() => ({
  activeStoreId: "store-a" as string | undefined,
  isLoaded: true,
  stores: [] as Array<{
    id: string;
    storeKey: string;
    displayName: string;
    storeCurrencyCode: string;
    storeCurrencySymbol: string;
    storeMode: number;
    isDefault: boolean;
  }>,
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  interface ControllerLike {
    hostConnected?: () => void;
    hostDisconnected?: () => void;
  }

  class TestLitElement extends HTMLElement {
    #controllers: ControllerLike[] = [];

    addController(controller: ControllerLike): void {
      this.#controllers.push(controller);
    }

    connectedCallback(): void {
      for (const controller of this.#controllers) {
        controller.hostConnected?.();
      }
    }

    disconnectedCallback(): void {
      for (const controller of this.#controllers) {
        controller.hostDisconnected?.();
      }
    }

    get updateComplete(): Promise<boolean> {
      return Promise.resolve(true);
    }

    requestUpdate(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    property: () => (_proto: unknown, _key: string) => {},
    state: () => (_proto: unknown, _key: string) => {},
    query: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {
    constructor(public readonly alias: string) {}
  },
  umbOpenModal: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/data-type", () => ({
  UmbDataTypeDetailRepository: class {
    requestByUnique = vi.fn(async () => ({ error: null }));
    byUnique = vi.fn(async () => null);
  },
}));

vi.mock("@umbraco-cms/backoffice/property-editor", () => ({
  UmbPropertyEditorConfigCollection: class {
    constructor(_values?: unknown) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/tiptap", () => ({}));
vi.mock("@settings/components/ucp-flow-tester.element.js", () => ({}));
vi.mock("@settings/components/return-reasons-tab.element.js", () => ({}));
vi.mock("@settings/components/custom-order-statuses-tab.element.js", () => ({}));
vi.mock("@settings/components/document-templates-tab.element.js", () => ({}));
vi.mock("@settings/components/search-providers-tab.element.js", () => ({}));
vi.mock("@settings/components/config-sync-tab.element.js", () => ({}));
vi.mock("@settings/contexts/store-settings-area-workspace.context-token.js", () => ({
  MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT: Symbol("MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT"),
}));

vi.mock("@mcp/components/mcp-settings-tab.element.js", () => ({}));
vi.mock("@mcp/modals/mcp-proposal-review-modal.token.js", () => ({
  MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL: Symbol("MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL"),
}));
vi.mock("@mcp/modals/mcp-provider-handoff-modal.token.js", () => ({
  MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL: Symbol("MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  getActiveStoreId: () => activeStoreMocks.activeStoreId,
  getActiveStoreState: () => ({
    loaded: true,
    isMultiStore: true,
    canSwitchStores: true,
    canViewAllStores: true,
    defaultStoreId: "store-a",
    activeStoreId: activeStoreMocks.activeStoreId,
    activeStore: null,
    stores: activeStoreMocks.stores,
  }),
  areAccessibleStoresLoaded: () => activeStoreMocks.isLoaded,
  getAccessibleStores: vi.fn(async () => ({
    loaded: true,
    isMultiStore: true,
    canSwitchStores: true,
    canViewAllStores: true,
    defaultStoreId: "store-a",
    activeStoreId: activeStoreMocks.activeStoreId,
    activeStore: null,
    stores: activeStoreMocks.stores,
  })),
  setActiveStore: vi.fn(),
  subscribeActiveStore: () => () => {},
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@shared/utils/navigation.js", () => navigationMocks);

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: (amount: number) => `£${amount}`,
}));

vi.mock("@markets/types/market.types.js", () => ({
  calculateGrossVatPreview: () => ({ net: 0, tax: 0, gross: 0 }),
}));

import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { MerchelloStoreConfigurationTabsElement } from "@settings/components/store-configuration-tabs.element.js";
import { getAccessibleStores, getActiveStoreState } from "@stores/services/active-store.store.js";

interface Deferred<T> {
  promise: Promise<T>;
  resolve: (value: T) => void;
}

function createDeferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

function createConfig(storeKey: string, name: string): StoreConfigurationDto {
  return {
    storeKey,
    store: {
      name,
      storeCurrencyCode: "GBP",
      invoiceNumberPrefix: "INV-",
    },
    invoiceReminders: {},
    policies: {},
    checkout: {},
    abandonedCheckout: {},
    email: { theme: {} },
    ucp: {},
  } as unknown as StoreConfigurationDto;
}

interface TestableTabsElement extends HTMLElement {
  _isLoading: boolean;
  _isSaving: boolean;
  _isDirty: boolean;
  _activeTab: string;
  _configuration: StoreConfigurationDto | null;
  _handleSave: () => Promise<void>;
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
}

describe("store-configuration-tabs element (FE-03)", () => {
  let element: TestableTabsElement | null = null;

  beforeEach(() => {
    vi.clearAllMocks();
    activeStoreMocks.activeStoreId = "store-a";
    activeStoreMocks.isLoaded = true;
    activeStoreMocks.stores = [];
    window.history.replaceState({}, "", "/");
    apiMocks.getDescriptionEditorSettings.mockResolvedValue({ data: null });
    apiMocks.getCountries.mockResolvedValue({ data: [] });
    apiMocks.getCurrencies.mockResolvedValue({ data: [] });
    apiMocks.getEmailSmtpStatus.mockResolvedValue({ data: null });
  });

  afterEach(() => {
    element?.remove();
    element = null;
  });

  it("blocks save while loading via both external trigger and Ctrl+S shortcut", async () => {
    const loadDeferred = createDeferred<{ data: StoreConfigurationDto }>();
    apiMocks.getStoreConfiguration.mockReturnValue(loadDeferred.promise);

    const saveStateEvents: Array<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }> = [];
    const onSaveState = (e: Event): void => {
      saveStateEvents.push((e as CustomEvent<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }>).detail);
    };
    window.addEventListener("merchello:settings-save-state", onSaveState);

    try {
      element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
      document.body.appendChild(element);

      // Simulate stale configuration still present while a store reload is in flight
      element._configuration = createConfig("store-a", "Store A");
      expect(element._isLoading).toBe(true);
      expect(saveStateEvents[saveStateEvents.length - 1]).toEqual({ isSaving: false, canSave: false, showFooter: true });

      // Attempt save via workspace button event and Ctrl+S while loading
      window.dispatchEvent(new CustomEvent("merchello:trigger-settings-save"));
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "s", ctrlKey: true }));
      await flushMicrotasks();

      expect(apiMocks.changeStoreConfiguration).not.toHaveBeenCalled();

      // Finish loading -> canSave becomes true
      loadDeferred.resolve({ data: createConfig("store-a", "Store A Fresh") });
      await flushMicrotasks();

      expect(element._isLoading).toBe(false);
      expect(saveStateEvents[saveStateEvents.length - 1]).toEqual({ isSaving: false, canSave: true, showFooter: true });
    } finally {
      window.removeEventListener("merchello:settings-save-state", onSaveState);
    }
  });

  it("discards out-of-order load responses so slow Store A response cannot clobber Store B", async () => {
    const storeALoad = createDeferred<{ data: StoreConfigurationDto }>();
    const storeBLoad = createDeferred<{ data: StoreConfigurationDto }>();

    apiMocks.getStoreConfiguration
      .mockReturnValueOnce(storeALoad.promise)
      .mockReturnValueOnce(storeBLoad.promise);

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);

    // Switch to Store B before Store A's load finishes
    activeStoreMocks.activeStoreId = "store-b";
    window.dispatchEvent(new CustomEvent("merchello:store-changed"));

    // Store B resolves first
    storeBLoad.resolve({ data: createConfig("store-b", "Store B") });
    await flushMicrotasks();

    expect(element._configuration?.storeKey).toBe("store-b");
    expect(element._configuration?.store.name).toBe("Store B");
    expect(element._isLoading).toBe(false);

    // Slow Store A response resolves afterwards -> must be ignored
    storeALoad.resolve({ data: createConfig("store-a", "Store A Stale") });
    await flushMicrotasks();

    expect(element._configuration?.storeKey).toBe("store-b");
    expect(element._configuration?.store.name).toBe("Store B");
  });

  it("loads the settings of the right store in a new browser tab, where the store is not known yet", async () => {
    const stores = createDeferred<void>();
    activeStoreMocks.activeStoreId = undefined;
    activeStoreMocks.isLoaded = false;
    const loadStores = vi.mocked(getAccessibleStores).getMockImplementation()!;
    vi.mocked(getAccessibleStores).mockImplementation(async () => {
      await stores.promise;
      activeStoreMocks.activeStoreId = "store-b";
      return getActiveStoreState();
    });
    apiMocks.getStoreConfiguration.mockResolvedValue({ data: createConfig("store-b", "Store B") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();
    expect(element._isLoading).toBe(true);
    expect(apiMocks.getStoreConfiguration).not.toHaveBeenCalled();

    stores.resolve();
    vi.mocked(getAccessibleStores).mockImplementation(loadStores);
    await vi.waitFor(() => expect(element?._isLoading).toBe(false));
    expect(element._configuration?.storeKey).toBe("store-b");
    expect(apiMocks.getStoreConfiguration).toHaveBeenCalledTimes(1);
  });

  it("loads again when the store changed during the load without an event", async () => {
    apiMocks.getStoreConfiguration.mockImplementationOnce(async () => {
      activeStoreMocks.activeStoreId = "store-b";
      return { data: createConfig("store-a", "Store A") };
    });
    apiMocks.getStoreConfiguration.mockResolvedValue({ data: createConfig("store-b", "Store B") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);

    await vi.waitFor(() => expect(element?._isLoading).toBe(false));
    expect(element._configuration?.storeKey).toBe("store-b");
  });

  it("discards slow Store A save response after switching to Store B", async () => {
    const storeAConfig = createConfig("store-a", "Store A");
    const storeBConfig = createConfig("store-b", "Store B");
    const saveADeferred = createDeferred<{ data: StoreConfigurationDto }>();

    apiMocks.getStoreConfiguration
      .mockResolvedValueOnce({ data: storeAConfig })
      .mockResolvedValueOnce({ data: storeBConfig });
    apiMocks.changeStoreConfiguration.mockReturnValue(saveADeferred.promise);

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    expect(element._configuration?.storeKey).toBe("store-a");

    // Start saving an edit in Store A (slow response)
    element._configuration = createConfig("store-a", "Store A edited");
    const savePromise = element._handleSave();
    expect(element._isSaving).toBe(true);

    // User switches to Store B while Store A save is in flight
    activeStoreMocks.activeStoreId = "store-b";
    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    await flushMicrotasks();

    expect(element._configuration?.storeKey).toBe("store-b");
    expect(element._configuration?.store.name).toBe("Store B");
    expect(element._isSaving).toBe(false);

    // Store A's slow save finally resolves -> must NOT overwrite Store B's configuration
    saveADeferred.resolve({ data: createConfig("store-a", "Store A Saved") });
    await savePromise;
    await flushMicrotasks();

    expect(element._configuration?.storeKey).toBe("store-b");
    expect(element._configuration?.store.name).toBe("Store B");
  });

  it("sends only the edited settings, with the values they replace", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });
    apiMocks.changeStoreConfiguration.mockResolvedValue({ data: createConfig("store-a", "New") });
    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    const config = element._configuration!;
    element._configuration = { ...config, store: { ...config.store, name: "New" } };
    await element._handleSave();
    expect(apiMocks.changeStoreConfiguration).toHaveBeenCalledExactlyOnceWith({
      storeKey: "store-a",
      changes: [{ field: "store.name", value: "New", expectedValue: "Store A" }],
    });

    // Nothing was edited since: only shows what is saved now
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Newer") });
    await element._handleSave();
    expect(apiMocks.changeStoreConfiguration).toHaveBeenCalledTimes(1);
    expect(element._configuration?.store.name).toBe("Newer");
  });

  it("keeps the edits after a conflict and confirms them with the next save", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });
    apiMocks.changeStoreConfiguration.mockResolvedValueOnce({
      error: new SettingConflictError("Changed.", [
        { field: "store.name", expectedValue: "Store A", currentValue: "Anna's name" },
      ]),
    });
    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();
    const config = element._configuration!;
    element._configuration = {
      ...config,
      store: { ...config.store, name: "Ben's name", invoiceNumberPrefix: "B-" },
    };
    element._isDirty = true;

    await element._handleSave();
    expect(element._configuration?.store.name).toBe("Ben's name");
    expect(element._isDirty).toBe(true);
    expect(element._isSaving).toBe(false);

    apiMocks.changeStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Ben's name") });
    await element._handleSave();
    expect(apiMocks.changeStoreConfiguration).toHaveBeenLastCalledWith({
      storeKey: "store-a",
      changes: [
        { field: "store.name", value: "Ben's name", expectedValue: "Anna's name" },
        { field: "store.invoiceNumberPrefix", value: "B-", expectedValue: "INV-" },
      ],
    });
    expect(element._isDirty).toBe(false);
  });

  it("wires isDirty to MerchelloSaveShortcutController so store switches warn on unsaved edits", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    element._isDirty = true;
    const beforeSwitchEvent = new CustomEvent<{ isDirty?: boolean }>("merchello:before-store-change", {
      cancelable: true,
      detail: {},
    });
    window.dispatchEvent(beforeSwitchEvent);

    expect(beforeSwitchEvent.defaultPrevented).toBe(true);
    expect(beforeSwitchEvent.detail.isDirty).toBe(true);
  });

  it("deep-links to the checkout tab when ?tab=checkout is present", async () => {
    window.history.replaceState({}, "", "/?tab=checkout");
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("uk", "UK Flagship") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    expect(element._activeTab).toBe("checkout");
  });

  it("skips loading and disables save when All Stores is selected in multi-store mode", async () => {
    activeStoreMocks.activeStoreId = "all";
    activeStoreMocks.stores = [
      {
        id: "store-a",
        storeKey: "default",
        displayName: "Default Store",
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
        storeMode: 0,
        isDefault: true,
      },
      {
        id: "store-b",
        storeKey: "uk",
        displayName: "UK Flagship",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        storeMode: 1,
        isDefault: false,
      },
    ];

    const saveStateEvents: Array<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }> = [];
    const onSaveState = (e: Event): void => {
      saveStateEvents.push((e as CustomEvent<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }>).detail);
    };
    window.addEventListener("merchello:settings-save-state", onSaveState);

    try {
      element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
      document.body.appendChild(element);
      await flushMicrotasks();

      expect(apiMocks.getStoreConfiguration).not.toHaveBeenCalled();
      expect(element._isLoading).toBe(false);
      expect(element._configuration).toBeNull();
      expect(saveStateEvents[saveStateEvents.length - 1]).toEqual({ isSaving: false, canSave: false, showFooter: true });
    } finally {
      window.removeEventListener("merchello:settings-save-state", onSaveState);
    }
  });

  it("S13-01: sets _isDirty = true across all configuration dataset and MCP mutation handlers", async () => {
    const cfg = createConfig("store-a", "Store A");
    cfg.checkout.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: cfg });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    const raw = element as unknown as {
      _isDirty: boolean;
      _handleStoreSettingsDatasetChange: (e: Event) => void;
      _handleInvoiceRemindersDatasetChange: (e: Event) => void;
      _handlePoliciesDatasetChange: (e: Event) => void;
      _handleCheckoutBrandingDatasetChange: (e: Event) => void;
      _handleUcpDatasetChange: (e: Event) => void;
      _handleMcpConfigChange: (e: CustomEvent<unknown>) => void;
    };

    const datasetEvent = (value: Array<{ alias: string; value: unknown }>) =>
      ({ target: { value } }) as unknown as Event;

    const cases: Array<() => void> = [
      () => raw._handleStoreSettingsDatasetChange(datasetEvent([{ alias: "name", value: "Renamed" }])),
      () => raw._handleInvoiceRemindersDatasetChange(datasetEvent([{ alias: "reminderDaysBeforeDue", value: 5 }])),
      () => raw._handlePoliciesDatasetChange(datasetEvent([{ alias: "termsUrl", value: "https://example.com/terms" }])),
      () => raw._handleCheckoutBrandingDatasetChange(datasetEvent([{ alias: "logoMaxWidth", value: 240 }])),
      () => raw._handleUcpDatasetChange(datasetEvent([{ alias: "publicBaseUrl", value: "https://shop.example.com" }])),
      () => raw._handleMcpConfigChange(new CustomEvent("change", { detail: { enabled: true, allowWriteProposals: false, publicBaseUrl: null, dailyToolCallQuota: 2000, defaultRateLimitPerMinute: 60, allowedScopes: [] } })),
    ];

    for (const mutate of cases) {
      raw._isDirty = false;
      mutate();
      expect(raw._isDirty).toBe(true);

      const beforeSwitchEvent = new CustomEvent<{ isDirty?: boolean }>("merchello:before-store-change", {
        cancelable: true,
        detail: {},
      });
      window.dispatchEvent(beforeSwitchEvent);
      expect(beforeSwitchEvent.defaultPrevented).toBe(true);
      expect(beforeSwitchEvent.detail.isDirty).toBe(true);
    }
  });

  it("redirects ?tab=search deep links to Providers > Search and opens united returns tab for ?tab=return-reasons", async () => {
    window.history.replaceState({}, "", "/?tab=search");
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    expect(navigationMocks.navigateToProviders).toHaveBeenCalledWith("search");

    element.remove();
    window.history.replaceState({}, "", "/?tab=return-reasons");
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    expect(element._activeTab).toBe("returns");
  });

  it("keeps Save footer visible on instant-save tabs when dirty, and blocks Ctrl+S when clean on instant-save tabs", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: createConfig("store-a", "Store A") });
    const saveStateEvents: Array<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }> = [];
    const onSaveState = (e: Event): void => {
      saveStateEvents.push((e as CustomEvent<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }>).detail);
    };
    window.addEventListener("merchello:settings-save-state", onSaveState);

    try {
      element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
      document.body.appendChild(element);
      await flushMicrotasks();

      const raw = element as unknown as {
        _setActiveTab: (tab: string) => void;
        _markDirty: () => void;
      };

      raw._setActiveTab("order-statuses");
      expect(saveStateEvents[saveStateEvents.length - 1]).toEqual({
        isSaving: false,
        canSave: false,
        showFooter: false,
      });

      window.dispatchEvent(new KeyboardEvent("keydown", { key: "s", ctrlKey: true }));
      await flushMicrotasks();
      expect(apiMocks.changeStoreConfiguration).not.toHaveBeenCalled();

      raw._markDirty();
      expect(saveStateEvents[saveStateEvents.length - 1]).toEqual({
        isSaving: false,
        canSave: true,
        showFooter: true,
      });
    } finally {
      window.removeEventListener("merchello:settings-save-state", onSaveState);
    }
  });

  it("blocks Save when self-service returns has zero resolutions enabled or a social link lacks https://", async () => {
    const cfg = createConfig("store-a", "Store A");
    cfg.returns = {
      enableCustomerSelfServiceReturns: true,
      returnWindowDays: 30,
      requireShippedForSelfService: true,
      defaultRestockingFeePercentage: 0,
      allowRefundResolution: false,
      allowStoreCreditResolution: false,
      allowExchangeResolution: false,
      autoRestockResellableByDefault: true,
      returnAddressOverride: null,
    };
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({ data: cfg });

    element = new MerchelloStoreConfigurationTabsElement() as unknown as TestableTabsElement;
    document.body.appendChild(element);
    await flushMicrotasks();

    await element._handleSave();
    expect(apiMocks.changeStoreConfiguration).not.toHaveBeenCalled();
    expect(element._activeTab).toBe("returns");

    // Fix returns resolution, add invalid social link URL -> blocks save and navigates to email tab
    cfg.returns.allowRefundResolution = true;
    cfg.email.socialLinks = [{ platform: "Website", label: "Site", url: "http://insecure.example" }];
    await element._handleSave();
    expect(apiMocks.changeStoreConfiguration).not.toHaveBeenCalled();
    expect(element._activeTab).toBe("email");
  });
});
