import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) =>
    class extends base {
      consumeContext(): void {}
    },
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
import {
  getAnalyticsFilterState,
  resetAnalyticsFilterState,
  setAnalyticsFilterState,
} from "@analytics/services/analytics-filter.store.js";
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
    resetAnalyticsFilterState();
    mockSuccessOverview();
  });

  afterEach(() => {
    resetPermissionsCache();
    resetAnalyticsFilterState();
    window.history.replaceState(window.history.state, "", "/");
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

  it("skips overview API calls when mounted on a specialist report and preserves shared date filter state", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });

    const customStart = new Date(2026, 0, 1);
    const customEnd = new Date(2026, 2, 31);
    setAnalyticsFilterState({
      dateRange: { startDate: customStart, endDate: customEnd },
      preset: "last7days",
      granularity: "Weekly",
    });

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    el.report = "tax";
    document.body.appendChild(el);
    await el.updateComplete;
    await Promise.resolve();
    await el.updateComplete;

    expect(apiMocks.getAnalyticsSummary).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector("merchello-analytics-tax-report")).not.toBeNull();
    expect(el.shadowRoot?.querySelector("uui-tab-group.report-tabs")).toBeNull();
    expect(getAnalyticsFilterState().preset).toBe("last7days");
    expect(getAnalyticsFilterState().granularity).toBe("Weekly");
    const headerEl = el.shadowRoot?.querySelector("merchello-analytics-header") as (HTMLElement & { preset?: string }) | null;
    expect(headerEl?.getAttribute("preset")).toBe("last7days");

    // Store switch while on Tax report must NOT trigger overview API calls
    window.dispatchEvent(new CustomEvent(MERCHELLO_STORE_CHANGED_EVENT));
    await el.updateComplete;
    await Promise.resolve();
    expect(apiMocks.getAnalyticsSummary).not.toHaveBeenCalled();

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

  it("redirects legacy ?tab=tax deep links to the Tax Liability child workspace", async () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });

    window.history.replaceState({}, "", "/?tab=tax");

    const el = document.createElement("merchello-analytics-workspace") as MerchelloAnalyticsWorkspaceElement;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(window.location.pathname).toContain("workspace/merchello-analytics-tax/edit/tax");
    expect(apiMocks.getAnalyticsSummary).not.toHaveBeenCalled();
    el.remove();
  });
});
