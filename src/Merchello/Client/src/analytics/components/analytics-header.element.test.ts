import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

import "@analytics/components/analytics-header.element.js";
import type { MerchelloAnalyticsHeader } from "@analytics/components/analytics-header.element.js";
import type { DateRangeChangeDetail } from "@analytics/types/analytics.types.js";

describe("merchello-analytics-header", () => {
  it("syncs compareState prop and emits immediately when clicking Custom compare preset", async () => {
    const el = document.createElement("merchello-analytics-header") as MerchelloAnalyticsHeader;
    el.dateRange = {
      startDate: new Date(2026, 10, 1),
      endDate: new Date(2026, 10, 30),
    };
    el.compareState = { isEnabled: true, preset: "previousYear" };
    document.body.appendChild(el);
    await el.updateComplete;

    const emitted: DateRangeChangeDetail[] = [];
    el.addEventListener("date-range-change", (e) => {
      emitted.push((e as CustomEvent<DateRangeChangeDetail>).detail);
    });

    // Click Custom button inside .compare-options
    const compareCustomBtn = Array.from(el.shadowRoot?.querySelectorAll(".compare-options uui-button") ?? [])
      .find((b) => b.textContent?.trim() === "Custom") as HTMLElement | undefined;
    expect(compareCustomBtn).toBeDefined();
    compareCustomBtn!.click();
    await el.updateComplete;

    expect(emitted.length).toBe(1);
    expect(emitted[0].compare.preset).toBe("custom");
    expect(emitted[0].compare.customStartDate).toBeInstanceOf(Date);
    expect(emitted[0].compare.customEndDate).toBeInstanceOf(Date);

    el.remove();
  });

  it("blocks ranges exceeding 730 days with an inline validation alert", async () => {
    const el = document.createElement("merchello-analytics-header") as MerchelloAnalyticsHeader;
    el.dateRange = {
      startDate: new Date(2026, 10, 1),
      endDate: new Date(2026, 10, 30),
    };
    document.body.appendChild(el);
    await el.updateComplete;

    const emitted: DateRangeChangeDetail[] = [];
    el.addEventListener("date-range-change", (e) => {
      emitted.push((e as CustomEvent<DateRangeChangeDetail>).detail);
    });

    // Open Custom main range picker
    const mainCustomBtn = Array.from(el.shadowRoot?.querySelectorAll(".preset-buttons uui-button") ?? [])
      .find((b) => b.textContent?.trim() === "Custom") as HTMLElement | undefined;
    mainCustomBtn!.click();
    await el.updateComplete;

    const inputs = el.shadowRoot?.querySelectorAll(".controls .custom-picker uui-input") ?? [];
    expect(inputs.length).toBe(2);

    const startInput = inputs[0] as HTMLInputElement;
    startInput.value = "2023-01-01";
    startInput.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    expect(emitted.length).toBe(0);
    const alert = el.shadowRoot?.querySelector(".controls .date-error[role='alert']");
    expect(alert?.textContent).toContain("730");

    el.remove();
  });

  it("sets waiting state on the active export button format", async () => {
    const el = document.createElement("merchello-analytics-header") as MerchelloAnalyticsHeader;
    el.isExporting = true;
    el.exportingFormat = "xlsx";
    el.activeTabLabel = "Tax liability";
    document.body.appendChild(el);
    await el.updateComplete;

    const exportBtns = Array.from(el.shadowRoot?.querySelectorAll(".export-actions uui-button") ?? []) as Array<HTMLElement & { state?: string }>;
    expect(exportBtns.length).toBe(2);
    expect(exportBtns[0].state).toBeUndefined();
    expect(exportBtns[1].state).toBe("waiting");
    expect(exportBtns[1].getAttribute("label")).toContain("Tax liability");

    el.remove();
  });
});
