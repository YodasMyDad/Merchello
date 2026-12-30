import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

import "@analytics/components/analytics-breakdown.element.js";
import type { MerchelloAnalyticsBreakdown } from "@analytics/components/analytics-breakdown.element.js";
import type { SalesBreakdownDto } from "@analytics/types/analytics.types.js";

describe("merchello-analytics-breakdown", () => {
  it("renders COGS, gross profit, and gross profit margin rows with pp change indicators", async () => {
    const el = document.createElement("merchello-analytics-breakdown") as MerchelloAnalyticsBreakdown;
    const data: SalesBreakdownDto = {
      grossSales: 1000,
      grossSalesChange: 12.5,
      discounts: 100,
      discountsChange: 5,
      returns: 50,
      returnsChange: -10,
      netSales: 850,
      netSalesChange: 10,
      shippingCharges: 40,
      shippingChargesChange: 0,
      paymentFees: 15,
      paymentFeesChange: 10,
      returnFees: 0,
      returnFeesChange: 0,
      taxes: 170,
      taxesChange: 8,
      totalSales: 1075,
      totalSalesChange: 9.5,
      totalCost: 340,
      totalCostChange: -4.2,
      grossProfit: 510,
      grossProfitChange: 18.4,
      grossProfitMargin: 60.0,
      grossProfitMarginChange: 3.5,
      giftCardsSold: 75,
      giftCardsSoldChange: 50,
      currencyCode: "GBP",
    };

    el.data = data;
    el.currencyCode = "GBP";
    el.currencySymbol = "£";
    el.isLoading = false;
    el.showChange = true;
    document.body.appendChild(el);
    await el.updateComplete;

    // Adopts standard table-container + merchello-table structure
    expect(el.shadowRoot?.querySelector(".table-container")).not.toBeNull();
    expect(el.shadowRoot?.querySelector("uui-table.merchello-table")).not.toBeNull();

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Payment fees");
    expect(text).toContain("£15.00");
    expect(text).toContain("Cost of goods sold (COGS)");
    expect(text).toContain("Gross profit");
    expect(text).toContain("Gross profit margin");
    expect(text).toContain("60.00%");
    expect(text).toContain("3.5pp");

    // Decrease in COGS (-4.2%) should render as favorable (positive CSS class)
    const rows = Array.from(el.shadowRoot?.querySelectorAll("uui-table-row") ?? []);
    const cogsRow = rows.find((r) => r.textContent?.includes("Cost of goods sold (COGS)"));
    expect(cogsRow?.querySelector(".change.positive")).not.toBeNull();

    // Sold gift cards are no part of the figures above them, so they come last. Without gift cards there is no such row
    const lastRow = rows[rows.length - 1];
    expect(lastRow.textContent).toContain("Gift cards sold");
    expect(lastRow.textContent).toContain("£75.00");
    el.data = { ...data, giftCardsSold: 0, giftCardsSoldChange: 0 };
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).not.toContain("Gift cards sold");

    el.remove();
  });
});
