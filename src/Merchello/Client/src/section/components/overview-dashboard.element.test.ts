import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const {
  getSetupStatusMock,
  getUpgradeStatusMock,
  getDashboardStatsMock,
  getOrderStatsMock,
  getOrdersMock,
  getMcpProposalsMock,
  settingsListeners,
  applyStoreSettingsMock,
} = vi.hoisted(() => ({
  getSetupStatusMock: vi.fn(),
  getUpgradeStatusMock: vi.fn(),
  getDashboardStatsMock: vi.fn(),
  getOrderStatsMock: vi.fn(),
  getOrdersMock: vi.fn(),
  getMcpProposalsMock: vi.fn(),
  settingsListeners: new Set<() => void>(),
  applyStoreSettingsMock: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) =>
    class extends base {
      consumeContext(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getSetupStatus: getSetupStatusMock,
    getUpgradeStatus: getUpgradeStatusMock,
    getDashboardStats: getDashboardStatsMock,
    getOrderStats: getOrderStatsMock,
    getOrders: getOrdersMock,
    getMcpProposals: getMcpProposalsMock,
  },
}));

vi.mock("@api/store-settings.js", () => ({
  applyStoreSettings: (patch: unknown) => {
    applyStoreSettingsMock(patch);
    for (const listener of settingsListeners) {
      listener();
    }
  },
  subscribeStoreSettings: (listener: () => void) => {
    settingsListeners.add(listener);
    return () => settingsListeners.delete(listener);
  },
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: vi.fn().mockResolvedValue(["*"]),
  hasPermission: vi.fn().mockReturnValue(true),
  hasAnyPermission: vi.fn().mockReturnValue(true),
  subscribePermissions: vi.fn(() => () => {}),
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    isMultiStore = false;
    activeStoreId: string | null = null;
    stores: unknown[] = [];
    activeStore = null;
  },
}));

vi.mock("@orders/components/order-table.element.js", () => ({}));
vi.mock("@setup/components/store-setup-wizard.element.js", () => ({}));
vi.mock("@upgrade/components/upgrade-assistant.element.js", () => ({}));

import "@section/components/overview-dashboard.element.js";
import type { MerchelloOverviewDashboardElement } from "@section/components/overview-dashboard.element.js";
import { applyStoreSettings } from "@api/store-settings.js";

function createSetupStatus(setupCompleted: boolean) {
  return {
    setupCompleted,
    storeMode: "simple" as const,
    isSimpleMode: true,
    storeName: "QA Store",
    storeCurrencyCode: "GBP",
    currencySymbol: "£",
    defaultShippingCountry: "GB",
    displayPricesIncTax: true,
    isCurrencyLocked: false,
    defaultWarehouseId: "wh-1",
    hasProducts: setupCompleted,
    hasOrders: setupCompleted,
    hasWarehouses: true,
    hasShippingOptions: true,
    hasTaxGroups: true,
    hasEnabledPaymentProviders: true,
    gettingStartedDismissed: false,
    checklist: [],
    starterKit: {
      isAvailable: true,
      isInstalled: setupCompleted,
      storefrontUrl: "/",
    },
  };
}

describe("merchello-overview-dashboard", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    settingsListeners.clear();
    getUpgradeStatusMock.mockResolvedValue({ data: { shouldShowUpgradeWizard: false, shouldShowUpgradeBanner: false } });
    getMcpProposalsMock.mockResolvedValue({ data: { items: [], totalItems: 0 } });
    getDashboardStatsMock.mockResolvedValue({
      data: {
        ordersThisMonth: 4,
        ordersChangePercent: 100,
        revenueThisMonth: 194.94,
        revenueChangePercent: 100,
        productCount: 7,
        productCountChange: 7,
        customerCount: 4,
        customerCountChange: 4,
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
      },
    });
    getOrderStatsMock.mockResolvedValue({
      data: {
        totalOrders: 4,
        pendingOrders: 1,
        awaitingFulfillment: 2,
        completedOrders: 1,
        unpaidOrders: 1,
        overdueOrders: 0,
      },
    });
    getOrdersMock.mockResolvedValue({
      data: {
        items: [{ id: "ord-1", invoiceNumber: "INV-0001" }],
        totalItems: 1,
      },
    });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("keeps the first-run setup wizard mounted when applyStoreSettings broadcasts during completion and loads metrics on setup-completed", async () => {
    getSetupStatusMock.mockResolvedValueOnce({ data: createSetupStatus(false) });

    const el = document.createElement("merchello-overview-dashboard") as MerchelloOverviewDashboardElement;
    document.body.appendChild(el);
    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelector("merchello-store-setup-wizard")).not.toBeNull();
    });

    // When the wizard finishes /setup/complete it calls applyStoreSettings({ setupCompleted: true })
    // before showing its completion screen. Overview MUST NOT prematurely refresh and unmount the wizard.
    getSetupStatusMock.mockResolvedValue({ data: createSetupStatus(true) });
    applyStoreSettings({ setupCompleted: true });
    await Promise.resolve();
    await el.updateComplete;

    expect(getSetupStatusMock).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot?.querySelector("merchello-store-setup-wizard")).not.toBeNull();
    expect(getDashboardStatsMock).not.toHaveBeenCalled();

    // Once the user clicks "Go to Dashboard" (wizard emits setup-completed), overview reloads status + metrics immediately.
    const wizard = el.shadowRoot!.querySelector("merchello-store-setup-wizard")!;
    wizard.dispatchEvent(new CustomEvent("setup-completed", { bubbles: true, composed: true }));

    await vi.waitFor(() => {
      expect(getDashboardStatsMock).toHaveBeenCalledTimes(1);
      expect(getOrderStatsMock).toHaveBeenCalledTimes(1);
      expect(getOrdersMock).toHaveBeenCalledTimes(1);
      expect(el.shadowRoot?.querySelector("merchello-store-setup-wizard")).toBeNull();
    });
  });

  it.each([
    { isUpgradeStateUnreadable: true, expected: "Nothing was changed or cancelled.", unexpected: "readiness checks passed", hasDismiss: false },
    { isUpgradeStateUnreadable: false, expected: "paused until you review pre-upgrade invoices", unexpected: "could not read", hasDismiss: true },
  ])("explains in the upgrade banner why invoice expiration is paused (unreadable: $isUpgradeStateUnreadable)", async ({ isUpgradeStateUnreadable, expected, unexpected, hasDismiss }) => {
    getSetupStatusMock.mockResolvedValue({ data: createSetupStatus(true) });
    getUpgradeStatusMock.mockResolvedValue({
      data: {
        isUpgradeStateUnreadable,
        legacyUnpaidInvoiceExpirationPaused: true,
        shouldShowUpgradeBanner: true,
        shouldShowUpgradeWizard: false,
        upgradeDismissed: false,
        blockerCount: 0,
        warningCount: 0,
        autoFixableCount: 0,
        passedCount: 0,
        totalChecks: 0,
      },
    });

    const el = document.createElement("merchello-overview-dashboard") as MerchelloOverviewDashboardElement;
    document.body.appendChild(el);

    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelector(".upgrade-banner-copy")?.textContent).toContain(expected);
    });
    const banner = el.shadowRoot!.querySelector(".upgrade-banner-box")!;
    expect(banner.textContent).not.toContain(unexpected);
    expect(banner.querySelector('uui-button[label="Dismiss upgrade reminder"]') !== null).toBe(hasDismiss);
  });
});
