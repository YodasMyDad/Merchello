import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

const apiMocks = vi.hoisted(() => ({
  getTaxLiabilityReport: vi.fn(),
  getProductPerformanceReport: vi.fn(),
  getInventoryValuationReport: vi.fn(),
  getCustomerCohortReport: vi.fn(),
  getPaymentReconciliationReport: vi.fn(),
  getDimensionalSalesReport: vi.fn(),
  getCurrentUserPermissions: vi.fn(),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import "@analytics/components/analytics-tax-report.element.js";
import "@analytics/components/analytics-product-report.element.js";
import "@analytics/components/analytics-inventory-report.element.js";
import "@analytics/components/analytics-cohort-report.element.js";
import "@analytics/components/analytics-payment-report.element.js";
import "@analytics/components/analytics-dimension-report.element.js";
import type { MerchelloAnalyticsTaxReportElement } from "@analytics/components/analytics-tax-report.element.js";
import type { MerchelloAnalyticsProductReportElement } from "@analytics/components/analytics-product-report.element.js";
import type { MerchelloAnalyticsInventoryReportElement } from "@analytics/components/analytics-inventory-report.element.js";
import type { MerchelloAnalyticsCohortReportElement } from "@analytics/components/analytics-cohort-report.element.js";
import type { MerchelloAnalyticsPaymentReportElement } from "@analytics/components/analytics-payment-report.element.js";
import type { MerchelloAnalyticsDimensionReportElement } from "@analytics/components/analytics-dimension-report.element.js";

describe("analytics child report components", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    resetPermissionsCache();
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [
        MERCHELLO_PERMISSIONS.reportsRead,
        MERCHELLO_PERMISSIONS.catalogRead,
        MERCHELLO_PERMISSIONS.settingsRead,
      ],
    });
  });

  afterEach(() => {
    resetPermissionsCache();
  });

  it("tax report resets store filters on reloadTrigger, preserves toolbar on error, and renders totals row", async () => {
    apiMocks.getTaxLiabilityReport
      .mockResolvedValueOnce({
        data: {
          currencyCode: "GBP", startDate: "2026-11-01", endDate: "2026-11-30",
          totalNetSales: 100, totalTaxableSales: 100, totalExemptSales: 0, totalReverseChargeSales: 0,
          totalZeroRatedSales: 0, totalTaxCollected: 20, totalInvoiceCount: 1,
          availableCountries: ["GB"],
          availableCountryOptions: [{ value: "GB", label: "United Kingdom" }],
          availableRegionOptions: [],
          availableTaxGroupOptions: [{ value: "tg-1", label: "UK VAT" }],
          page: 1, pageSize: 50, totalItems: 1, totalPages: 1,
          items: [{
            countryCode: "GB", countryName: "United Kingdom", regionCode: "", regionName: "",
            taxGroupId: "tg-1", taxGroupName: "UK VAT", taxRate: 20, taxStatus: "Taxable",
            isReverseCharge: false, isTaxExempt: false, invoiceCount: 1,
            netSales: 100, taxableSales: 100, exemptSales: 0, taxCollected: 20, grossTotal: 120,
          }],
        },
      })
      .mockResolvedValueOnce({ error: { message: "Tax query failed" } });

    const el = document.createElement("merchello-analytics-tax-report") as MerchelloAnalyticsTaxReportElement;
    el.startDate = "2026-11-01";
    el.endDate = "2026-11-30";
    el.currencyCode = "GBP";
    el.currencySymbol = "£";
    document.body.appendChild(el);
    await el.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".totals-row")).not.toBeNull();
    expect(el.shadowRoot?.textContent).toContain("£120.00"); // Gross total column

    // Store switch clears stale report & triggers error state while keeping toolbar mounted
    el.reloadTrigger = 1;
    await el.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".toolbar")).not.toBeNull();
    expect(el.shadowRoot?.querySelector("[role='alert']")?.textContent).toContain("Tax query failed");
    // Summary cards must show placeholder "—", NOT stale Store A figures!
    expect(el.shadowRoot?.querySelector(".summary-value")?.textContent?.trim()).toBe("—");

    el.remove();
  });

  it("product and inventory reports render canonical SPA drill-down links and clear warehouse filter on store switch", async () => {
    apiMocks.getProductPerformanceReport.mockResolvedValue({
      data: {
        currencyCode: "USD", startDate: "2026-11-01", endDate: "2026-11-30", groupBy: "Sku",
        totalOrderCount: 2, totalUnitsSold: 3, totalUnitsReturned: 1, overallReturnRatePercent: 33.3,
        totalGrossRevenue: 300, totalDiscounts: 10, totalReturnsAmount: 100, totalNetRevenue: 190,
        totalCost: 90, totalGrossProfit: 100, overallGrossMarginPercent: 52.6,
        page: 1, pageSize: 50, totalItems: 1, totalPages: 1,
        items: [{
          groupKey: "JKT-M", label: "Storm Jacket", secondaryLabel: "M",
          productId: "prod-1", productRootId: "root-1", collectionId: null, vendor: "Nordic",
          unitsSold: 3, orderCount: 2, grossRevenue: 300, discounts: 10, returnsAmount: 100,
          netRevenue: 190, totalCost: 90, grossProfit: 100, grossMarginPercent: 52.6,
          unitsReturned: 1, returnRatePercent: 33.3,
        }],
      },
    });

    const prodEl = document.createElement("merchello-analytics-product-report") as MerchelloAnalyticsProductReportElement;
    prodEl.startDate = "2026-11-01";
    prodEl.endDate = "2026-11-30";
    prodEl.currencyCode = "USD";
    prodEl.currencySymbol = "$";
    document.body.appendChild(prodEl);
    await prodEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await prodEl.updateComplete;

    const prodLink = prodEl.shadowRoot?.querySelector("a.entity-link") as HTMLAnchorElement | null;
    expect(prodLink).not.toBeNull();
    expect(prodLink?.getAttribute("href")).toContain("edit/products/root-1/variant/prod-1");
    expect(prodEl.shadowRoot?.querySelector(".totals-row")).not.toBeNull();
    prodEl.remove();

    apiMocks.getInventoryValuationReport.mockResolvedValue({
      data: {
        currencyCode: "USD", startDate: "2026-11-01", endDate: "2026-11-30", filter: "All",
        deadStockDays: 60, lowStockThreshold: 5, totalSkus: 1, totalOnHandUnits: 10,
        totalReservedUnits: 2, totalAvailableUnits: 8, totalBackorderedUnits: 0,
        totalInventoryCostValue: 400, totalInventoryRetailValue: 1000, averageSellThroughRatePercent: 50,
        lowStockCount: 0, outOfStockCount: 0, deadStockCount: 0, deadStockCostValue: 0,
        filteredTotalOnHandUnits: 10, filteredTotalReservedUnits: 2, filteredTotalAvailableUnits: 8,
        filteredTotalInventoryCostValue: 400, filteredTotalInventoryRetailValue: 1000,
        filteredTotalUnitsSold: 10, filteredAverageSellThroughRatePercent: 50,
        warehouses: [{ id: "wh-1", name: "Central Hub", code: "WH1" }],
        page: 1, pageSize: 50, totalItems: 1, totalPages: 1,
        items: [{
          productId: "prod-1", productRootId: "root-1", warehouseId: "wh-1", warehouseName: "Central Hub",
          sku: "JKT-M", productName: "Storm Jacket", variantName: "M", vendor: "Nordic",
          trackStock: true, onHand: 10, reserved: 2, available: 8, effectiveReorderPoint: 5,
          unitCost: 40, unitPrice: 100, inventoryCostValue: 400, inventoryRetailValue: 1000,
          unitsSoldInPeriod: 10, sellThroughRatePercent: 50, lastSoldUtc: null,
          daysSinceLastSale: 2, daysOfInventoryRemaining: 24, healthStatus: "Healthy",
          isLowStock: false, isOutOfStock: false, isDeadStock: false,
        }],
      },
    });

    const invEl = document.createElement("merchello-analytics-inventory-report") as MerchelloAnalyticsInventoryReportElement;
    invEl.startDate = "2026-11-01";
    invEl.endDate = "2026-11-30";
    invEl.currencyCode = "USD";
    invEl.currencySymbol = "$";
    document.body.appendChild(invEl);
    await invEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await invEl.updateComplete;

    const links = Array.from(invEl.shadowRoot?.querySelectorAll("a.entity-link") ?? []) as HTMLAnchorElement[];
    expect(links.some((a) => a.getAttribute("href")?.includes("edit/products/root-1/variant/prod-1"))).toBe(true);
    expect(links.some((a) => a.getAttribute("href")?.includes("edit/warehouses/wh-1"))).toBe(true);

    // Select warehouse then trigger store switch -> warehouseId must clear on store switch
    const whSelect = invEl.shadowRoot?.querySelector("uui-select[label='Warehouse']") as HTMLSelectElement;
    whSelect.value = "wh-1";
    whSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await invEl.updateComplete;
    expect(invEl.getExportQuery().warehouseId).toBe("wh-1");

    invEl.reloadTrigger = 1;
    await invEl.updateComplete;
    expect(invEl.getExportQuery().warehouseId).toBeUndefined();

    // Without catalogRead / settingsRead, entity links must not be rendered
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.reportsRead],
    });
    await invEl.updateComplete;
    expect(invEl.shadowRoot?.querySelectorAll("a.entity-link").length ?? 0).toBe(0);
    invEl.remove();
  });

  it("inventory report binds totals row strictly to backend filtered totals across pages", async () => {
    apiMocks.getInventoryValuationReport.mockResolvedValue({
      data: {
        currencyCode: "USD", startDate: "2026-11-01", endDate: "2026-11-30", filter: "LowStock",
        deadStockDays: 60, lowStockThreshold: 5, totalSkus: 100, totalOnHandUnits: 1000,
        totalReservedUnits: 50, totalAvailableUnits: 950, totalBackorderedUnits: 0,
        totalInventoryCostValue: 50000, totalInventoryRetailValue: 100000, averageSellThroughRatePercent: 40,
        lowStockCount: 60, outOfStockCount: 0, deadStockCount: 0, deadStockCostValue: 0,
        filteredTotalOnHandUnits: 180, filteredTotalReservedUnits: 20, filteredTotalAvailableUnits: 160,
        filteredTotalInventoryCostValue: 7200, filteredTotalInventoryRetailValue: 18000,
        filteredTotalUnitsSold: 90, filteredAverageSellThroughRatePercent: 33.3,
        warehouses: [{ id: "wh-1", name: "Central Hub", code: "WH1" }],
        page: 1, pageSize: 50, totalItems: 60, totalPages: 2,
        items: [{
          productId: "prod-1", productRootId: "root-1", warehouseId: "wh-1", warehouseName: "Central Hub",
          sku: "JKT-M", productName: "Storm Jacket", variantName: "M", vendor: "Nordic",
          trackStock: true, onHand: 3, reserved: 1, available: 2, effectiveReorderPoint: 5,
          unitCost: 40, unitPrice: 100, inventoryCostValue: 120, inventoryRetailValue: 300,
          unitsSoldInPeriod: 4, sellThroughRatePercent: 57.1, lastSoldUtc: null,
          daysSinceLastSale: 2, daysOfInventoryRemaining: 10, healthStatus: "LowStock",
          isLowStock: true, isOutOfStock: false, isDeadStock: false,
        }],
      },
    });

    const invEl = document.createElement("merchello-analytics-inventory-report") as MerchelloAnalyticsInventoryReportElement;
    invEl.startDate = "2026-11-01";
    invEl.endDate = "2026-11-30";
    invEl.currencyCode = "USD";
    invEl.currencySymbol = "$";
    document.body.appendChild(invEl);
    await invEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await invEl.updateComplete;

    const totalsText = invEl.shadowRoot?.querySelector(".totals-row")?.textContent ?? "";
    expect(totalsText).toContain("180");
    expect(totalsText).toContain("$7,200.00");
    expect(totalsText).toContain("90");
    expect(totalsText).toContain("33.3%");
    expect(invEl.shadowRoot?.querySelector("merchello-pagination")).not.toBeNull();
    invEl.remove();
  });

  it("cohort report renders sticky column, preserves <0.5% retention precision, and opens accessible detail bar on cell click", async () => {
    apiMocks.getCustomerCohortReport.mockResolvedValue({
      data: {
        currencyCode: "USD", startDate: "2026-11-01", endDate: "2026-11-30",
        newCustomerCount: 250, returningCustomerCount: 1, newCustomerRevenue: 25000, returningCustomerRevenue: 100,
        newCustomerOrderCount: 250, returningCustomerOrderCount: 1,
        newCustomerAverageOrderValue: 100, returningCustomerAverageOrderValue: 100,
        returningCustomerRatePercent: 0.4, totalCustomersWithOrders: 251,
        averageLtv: 100, medianLtv: 100, p75Ltv: 100, p90Ltv: 100,
        averageOrdersPerCustomer: 1, repeatPurchaseRatePercent: 0.4, maxMonthOffset: 1,
        cohorts: [{
          cohortMonth: "2026-10", cohortSize: 250, cohortTotalRevenue: 25100, averageCohortLtv: 100.4,
          periods: [
            { monthOffset: 0, activeCustomers: 250, retentionRatePercent: 100, revenue: 25000 },
            { monthOffset: 1, activeCustomers: 1, retentionRatePercent: 0.4, revenue: 100 },
          ],
        }],
      },
    });

    const cohortEl = document.createElement("merchello-analytics-cohort-report") as MerchelloAnalyticsCohortReportElement;
    cohortEl.startDate = "2026-11-01";
    cohortEl.endDate = "2026-11-30";
    cohortEl.currencyCode = "USD";
    cohortEl.currencySymbol = "$";
    document.body.appendChild(cohortEl);
    await cohortEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await cohortEl.updateComplete;

    expect(cohortEl.shadowRoot?.querySelector(".sticky-col")).not.toBeNull();
    expect(cohortEl.shadowRoot?.querySelector(".heatmap-legend")).not.toBeNull();

    const cellBtns = Array.from(cohortEl.shadowRoot?.querySelectorAll(".cohort-cell-btn") ?? []) as HTMLButtonElement[];
    expect(cellBtns.length).toBe(2);
    // 0.4% retention must NOT round to 0%!
    expect(cellBtns[1].textContent).toContain("0.4%");

    // Keyboard/touch selection opens accessible detail bar with revenue
    cellBtns[1].click();
    await cohortEl.updateComplete;
    const detailBar = cohortEl.shadowRoot?.querySelector(".cohort-detail-bar");
    expect(detailBar?.textContent).toContain("$100.00");
    expect(detailBar?.textContent).toContain("1 / 250");

    cohortEl.remove();
  });

  it("payment reconciliation report exposes provider/currency filters, provider fees, open disputes, and totals row", async () => {
    apiMocks.getPaymentReconciliationReport.mockResolvedValue({
      data: {
        currencyCode: "USD", startDate: "2026-11-01", endDate: "2026-11-30",
        totalCaptured: 100, totalAuthorizedPending: 0, totalRefunded: 0, totalChargedBack: 0,
        totalOpenDisputes: 25, totalNetCollected: 100, totalGiftCardsRedeemed: 40, totalExpectedStoreAmount: 100,
        totalGrossSettledAmount: 100, totalSettledAmount: 96.8, totalProviderFeesAmount: 3.2,
        totalRealizedFxVariance: 0, totalTransactions: 1, settledTransactionCount: 1,
        availableProviders: [{ value: "stripe", label: "stripe" }],
        availableCurrencies: [{ value: "USD", label: "USD" }],
        page: 1, pageSize: 50, totalItems: 1, totalPages: 1,
        items: [{
          paymentProviderAlias: "stripe", currencyCode: "USD", settlementCurrencyCode: "USD",
          capturedCount: 1, capturedAmount: 100, capturedNativeAmount: 100,
          authorizedPendingCount: 0, authorizedPendingAmount: 0,
          refundCount: 0, refundedAmount: 0, chargebackCount: 0, chargedBackAmount: 0,
          openDisputeCount: 1, openDisputeAmount: 25, netCollectedAmount: 100,
          settledPaymentCount: 1, expectedStoreAmount: 100, grossSettledAmount: 100,
          settledAmount: 96.8, providerFeesAmount: 3.2, realizedFxVariance: 0,
          averagePricingRate: null, averageSettlementRate: null,
        }],
      },
    });

    const payEl = document.createElement("merchello-analytics-payment-report") as MerchelloAnalyticsPaymentReportElement;
    payEl.startDate = "2026-11-01";
    payEl.endDate = "2026-11-30";
    payEl.currencyCode = "USD";
    payEl.currencySymbol = "$";
    document.body.appendChild(payEl);
    await payEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await payEl.updateComplete;

    expect(payEl.shadowRoot?.querySelectorAll(".toolbar uui-select").length).toBe(2);
    expect(payEl.shadowRoot?.textContent).toContain("Provider fees");
    expect(payEl.shadowRoot?.textContent).toContain("Open disputes");
    expect(payEl.shadowRoot?.textContent).toContain("$3.20");
    expect(payEl.shadowRoot?.textContent).toMatch(/Gift cards redeemed:\s*\$40\.00/);
    expect(payEl.shadowRoot?.querySelector(".totals-row")).not.toBeNull();

    payEl.remove();
  });

  it("dimension report switches to UTM Source/Medium, Campaign, Source, and Referrer dimensions and exposes export query", async () => {
    apiMocks.getDimensionalSalesReport.mockResolvedValue({
      data: {
        currencyCode: "USD",
        startDate: "2026-12-01",
        endDate: "2026-12-19",
        dimension: "UtmSourceMedium",
        totalOrders: 3,
        totalUnitsSold: 4,
        totalGrossSales: 450,
        totalDiscounts: 0,
        totalReturns: 30,
        totalNetSales: 420,
        totalShipping: 0,
        totalTaxes: 0,
        totalSales: 420,
        page: 1,
        pageSize: 50,
        totalItems: 1,
        totalPages: 1,
        items: [
          {
            dimensionKey: "meta / paid_social",
            label: "meta / paid_social",
            secondaryLabel: null,
            orderCount: 2,
            unitsSold: 3,
            grossSales: 300,
            discounts: 0,
            returns: 30,
            netSales: 270,
            shipping: 0,
            taxes: 0,
            totalSales: 270,
            averageOrderValue: 135,
            shareOfSalesPercent: 64.3,
            nativeTotalSales: null,
            nativeCurrencyCode: null,
          },
        ],
      },
    });

    const dimEl = document.createElement("merchello-analytics-dimension-report") as MerchelloAnalyticsDimensionReportElement;
    dimEl.startDate = "2026-12-01";
    dimEl.endDate = "2026-12-19";
    dimEl.currencyCode = "USD";
    dimEl.currencySymbol = "$";
    document.body.appendChild(dimEl);
    await dimEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await dimEl.updateComplete;

    const buttons = Array.from(dimEl.shadowRoot?.querySelectorAll(".toolbar uui-button") ?? []);
    const labels = buttons.map((b) => b.textContent?.trim() ?? "");
    expect(labels).toContain("Source / Medium");
    expect(labels).toContain("Campaign");
    expect(labels).toContain("UTM Source");
    expect(labels).toContain("Referrer");

    const sourceMediumBtn = buttons.find((b) => b.textContent?.trim() === "Source / Medium") as HTMLElement;
    sourceMediumBtn.click();
    await dimEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await dimEl.updateComplete;

    expect(apiMocks.getDimensionalSalesReport).toHaveBeenLastCalledWith(
      expect.objectContaining({ dimension: "UtmSourceMedium" }),
    );
    expect(dimEl.getExportQuery()).toEqual(expect.objectContaining({ dimension: "UtmSourceMedium" }));
    expect(dimEl.shadowRoot?.textContent).toContain("meta / paid_social");

    const campaignBtn = buttons.find((b) => b.textContent?.trim() === "Campaign") as HTMLElement;
    campaignBtn.click();
    await dimEl.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await dimEl.updateComplete;

    expect(dimEl.getExportQuery()).toEqual(expect.objectContaining({ dimension: "UtmCampaign" }));

    dimEl.remove();
  });
});
