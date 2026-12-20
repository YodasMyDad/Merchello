import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

const apiMocks = vi.hoisted(() => ({
  getAnalyticsSummary: vi.fn(),
  getSalesTimeSeriesWithTotals: vi.fn(),
  getAovTimeSeriesWithTotals: vi.fn(),
  getSalesBreakdown: vi.fn(),
  getBestSellersReport: vi.fn(),
  getTaxLiabilityReport: vi.fn(),
  downloadAnalyticsReportExport: vi.fn(),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencyCode: () => "GBP",
  getCurrencySymbol: () => "£",
  getStoreSettings: vi.fn().mockResolvedValue({ currencyCode: "GBP", currencySymbol: "£" }),
}));

vi.mock("@extensions/components/merchello-extension-slots.element.js", () => ({}));

import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import "@analytics/components/analytics-workspace.element.js";
import type { MerchelloAnalyticsWorkspaceElement } from "@analytics/components/analytics-workspace.element.js";

function mockSuccessOverview(): void {
  apiMocks.getAnalyticsSummary.mockResolvedValue({
    data: {
      grossSales: 1000, grossSalesChange: 10, returningCustomerRate: 25, returningCustomerRateChange: 5,
      ordersFulfilled: 8, ordersFulfilledChange: 0, totalOrders: 10, totalOrdersChange: 2,
      grossSalesSparkline: [100, 200], returningCustomerSparkline: [20, 25],
      ordersFulfilledSparkline: [4, 4], totalOrdersSparkline: [5, 5],
    },
  });
  apiMocks.getSalesTimeSeriesWithTotals.mockResolvedValue({
    data: { dataPoints: [], periodTotal: 1000, comparisonTotal: 900, percentChange: 11.1, granularity: "Daily" },
  });
  apiMocks.getAovTimeSeriesWithTotals.mockResolvedValue({
    data: { dataPoints: [], periodTotal: 100, comparisonTotal: 95, percentChange: 5.3, granularity: "Daily" },
  });
  apiMocks.getSalesBreakdown.mockResolvedValue({
    data: {
      grossSales: 1000, grossSalesChange: 0, discounts: 0, discountsChange: 0,
      returns: 0, returnsChange: 0, netSales: 1000, netSalesChange: 0,
      shippingCharges: 0, shippingChargesChange: 0, paymentFees: 0, paymentFeesChange: 0,
      returnFees: 0, returnFeesChange: 0, taxes: 0, taxesChange: 0,
      totalSales: 1000, totalSalesChange: 0, totalCost: 400, totalCostChange: 0,
      grossProfit: 600, grossProfitChange: 0, grossProfitMargin: 60, grossProfitMarginChange: 0,
    },
  });
  apiMocks.getBestSellersReport.mockResolvedValue({
    data: { currencyCode: "GBP", startDate: "2026-11-01", endDate: "2026-11-30", totalUnitsSold: 10, totalNetRevenue: 1000, items: [] },
  });
  apiMocks.getTaxLiabilityReport.mockResolvedValue({
    data: {
      currencyCode: "GBP", startDate: "2026-11-01", endDate: "2026-11-30",
      totalNetSales: 0, totalTaxableSales: 0, totalExemptSales: 0, totalReverseChargeSales: 0,
      totalZeroRatedSales: 0, totalTaxCollected: 0, totalInvoiceCount: 0,
      availableCountries: [], availableCountryOptions: [], availableRegionOptions: [], availableTaxGroupOptions: [],
      page: 1, pageSize: 50, totalItems: 0, totalPages: 1, items: [],
    },
  });
}

describe("merchello-analytics-workspace", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    resetPermissionsCache();
    mockSuccessOverview();
  });

  afterEach(() => {
    resetPermissionsCache();
    window.history.replaceState(window.history.state, "", window.location.pathname);
  });

  it("blocks all API calls and renders access-denied message when user lacks ReportsRead permission", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.ordersRead],
    });

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    document.body.appendChild(el);
    await el.updateComplete;
    await Promise.resolve();
    await el.updateComplete;

    expect(apiMocks.getAnalyticsSummary).not.toHaveBeenCalled();
    expect(apiMocks.getSalesBreakdown).not.toHaveBeenCalled();
    expect(el.shadowRoot?.textContent).toContain("do not have permission");

    el.remove();
  });

  it("skips overview API calls when store switches on a non-overview tab and reloads lazily on return", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    document.body.appendChild(el);
    await el.updateComplete;
    await Promise.resolve();
    await el.updateComplete;

    expect(apiMocks.getAnalyticsSummary).toHaveBeenCalledTimes(1);

    // Switch to Tax Liability tab
    const tabs = Array.from(el.shadowRoot?.querySelectorAll("uui-tab") ?? []) as HTMLElement[];
    const taxTab = tabs.find((t) => t.textContent?.includes("Tax liability"));
    expect(taxTab).toBeDefined();
    taxTab!.click();
    await el.updateComplete;

    // Trigger store switch while on Tax tab -> must NOT fire overview calls
    window.dispatchEvent(new CustomEvent(MERCHELLO_STORE_CHANGED_EVENT));
    await el.updateComplete;
    await Promise.resolve();
    expect(apiMocks.getAnalyticsSummary).toHaveBeenCalledTimes(1);

    // Switching back to Overview lazily loads fresh store overview data
    const overviewTab = tabs.find((t) => t.textContent?.includes("Overview"));
    overviewTab!.click();
    await el.updateComplete;
    await Promise.resolve();
    expect(apiMocks.getAnalyticsSummary).toHaveBeenCalledTimes(2);

    el.remove();
  });

  it("surfaces Best Sellers error inline without destroying the Overview dashboard", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });
    apiMocks.getBestSellersReport.mockResolvedValueOnce({
      error: { message: "Best sellers timed out" },
    });

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    document.body.appendChild(el);
    await el.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const bestSellersEl = el.shadowRoot?.querySelector("merchello-analytics-best-sellers") as (HTMLElement & { errorMessage?: string }) | null;
    expect(bestSellersEl).not.toBeNull();
    expect(bestSellersEl?.errorMessage).toBe("Best sellers timed out");
    expect(el.shadowRoot?.querySelector("merchello-analytics-breakdown")).not.toBeNull();

    el.remove();
  });

  it("syncs active tab to ?tab= query param and preserves history state", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    document.body.appendChild(el);
    await el.updateComplete;
    await Promise.resolve();
    await el.updateComplete;

    const tabs = Array.from(el.shadowRoot?.querySelectorAll("uui-tab") ?? []) as HTMLElement[];
    const taxTab = tabs.find((t) => t.textContent?.includes("Tax liability"));
    taxTab!.click();
    await el.updateComplete;

    expect(new URLSearchParams(window.location.search).get("tab")).toBe("tax");

    const overviewTab = tabs.find((t) => t.textContent?.includes("Overview"));
    overviewTab!.click();
    await el.updateComplete;

    expect(new URLSearchParams(window.location.search).get("tab")).toBeNull();
    el.remove();
  });
});
