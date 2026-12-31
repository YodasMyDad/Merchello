import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "@umbraco-cms/backoffice/external/lit";
import type { OrderDetailDto, OrderExportItemDto } from "@orders/types/order.types.js";

const mocks = vi.hoisted(() => ({ exportOrders: vi.fn(), downloadCsv: vi.fn() }));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {},
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@umbraco-cms/backoffice/workspace", () => ({ UMB_WORKSPACE_CONTEXT: Symbol("workspace") }));
vi.mock("@umbraco-cms/backoffice/current-user", () => ({ UMB_CURRENT_USER_CONTEXT: Symbol("current-user") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: { exportOrders: mocks.exportOrders } }));
vi.mock("@shared/utils/index.js", async (original) => ({
  ...(await original<typeof import("@shared/utils/index.js")>()),
  downloadCsv: mocks.downloadCsv,
}));

vi.stubGlobal(
  "ResizeObserver",
  class {
    observe(): void {}
    unobserve(): void {}
    disconnect(): void {}
  },
);
HTMLElement.prototype.attachInternals = function () {
  return {
    setFormValue: () => {},
    setValidity: () => {},
    checkValidity: () => true,
    states: new Set(),
    validity: { valid: true },
  } as unknown as ElementInternals;
};

import { MerchelloOrderDetailElement } from "@orders/components/order-detail.element.js";
import { MerchelloExportModalElement } from "@orders/modals/export-modal.element.js";

function renderPage(amounts: Partial<OrderDetailDto>): HTMLElement {
  const element = new MerchelloOrderDetailElement();
  const order = {
    id: "invoice-1",
    invoiceNumber: "INV-1",
    dateCreated: "2026-05-02T00:00:00Z",
    currencyCode: "EUR",
    currencySymbol: "€",
    storeCurrencyCode: "GBP",
    storeCurrencySymbol: "£",
    subTotal: 100,
    discountTotal: 0,
    discounts: [],
    shippingCost: 0,
    tax: 20,
    total: 120,
    amountPaid: 0,
    balanceDue: 0,
    creditDue: 0,
    orders: [],
    notes: [],
    ...amounts,
  } as unknown as OrderDetailDto;
  Object.assign(element, { _order: order, _isLoading: false });
  const page = document.createElement("div");
  render(element.render(), page);
  return page;
}

function renderOrderPage(amounts: Partial<OrderDetailDto>): string[] {
  const page = renderPage(amounts);
  return Array.from(page.querySelectorAll(".summary-row")).map((row) => row.textContent!.replace(/\s+/g, " ").trim());
}

async function exportCsv(item: Partial<OrderExportItemDto>): Promise<[string[], string[]]> {
  mocks.exportOrders.mockResolvedValue({
    data: [
      {
        invoiceNumber: "INV-1",
        invoiceDate: "2026-05-02T00:00:00Z",
        paymentStatus: "Paid",
        billingName: "Ada",
        currencyCode: "EUR",
        storeCurrencyCode: "GBP",
        total: 120,
        paymentFee: 5,
        paymentFeeInStoreCurrency: 4.27,
        ...item,
      },
    ],
  });
  const modal = new MerchelloExportModalElement();
  document.body.appendChild(modal);
  await modal.updateComplete;
  await (modal as unknown as { _handleExport(): Promise<void> })._handleExport();
  const [header, row] = (mocks.downloadCsv.mock.calls[0][0] as string).split(/\r?\n/);
  return [header.split(","), row.split(",")];
}

describe("adjustments after tax", () => {
  beforeEach(() => vi.clearAllMocks());
  afterEach(() => document.body.replaceChildren());

  it("have a row on the order page, just before the total", () => {
    const rows = renderOrderPage({ adjustmentsAfterTax: -1.25, adjustmentsAfterTaxInStoreCurrency: -1.07, total: 118.75 });
    const index = rows.findIndex((row) => row.startsWith("Adjustments"));
    expect(rows[index]).toBe("Adjustments -€1.25 (-£1.07)");
    expect(rows[index - 1]).toContain("Tax");
    expect(rows[index + 1]).toContain("€118.75");
  });

  it("have no row on the order page when there are none", () => {
    expect(renderOrderPage({ adjustmentsAfterTax: 0 }).filter((row) => row.startsWith("Adjustments"))).toEqual([]);
  });

  it("are the last columns of the export", async () => {
    const [header, row] = await exportCsv({ adjustmentsAfterTax: 1.25, adjustmentsAfterTaxInStoreCurrency: 1.07 });
    expect(header.slice(-3)).toEqual(["Payment Fee (Store)", "Adjustments After Tax", "Adjustments After Tax (Store)"]);
    expect(row.slice(-3)).toEqual(["4.27", "1.25", "1.07"]);
    mocks.downloadCsv.mockClear();
    const [, takenOff] = await exportCsv({ adjustmentsAfterTax: -1.25, adjustmentsAfterTaxInStoreCurrency: -1.07 });
    expect(takenOff.slice(-2)).toEqual(["-1.25", "-1.07"]);
  });

  it("are left empty in the store currency when that amount is not known", async () => {
    const [, unknown] = await exportCsv({ adjustmentsAfterTax: 1.25, adjustmentsAfterTaxInStoreCurrency: null });
    expect(unknown.slice(-2)).toEqual(["1.25", ""]);
    mocks.downloadCsv.mockClear();
    const [, none] = await exportCsv({ adjustmentsAfterTax: 0, adjustmentsAfterTaxInStoreCurrency: null });
    expect(none.slice(-2)).toEqual(["0.00", "0.00"]);
  });
});

describe("balance on the order page", () => {
  const due = { balanceDue: 30, balanceDueInStoreCurrency: 25, dueDate: "2026-05-01T00:00:00Z", daysUntilDue: 4 };

  it("is asked for while the order is underpaid", () => {
    const page = renderPage({ ...due, balanceStatusCssClass: "underpaid", balanceStatusLabel: "Balance Due" });
    expect(page.querySelector(".summary-row.balance")?.textContent).toContain("€30.00");
    expect(page.querySelector(".status-banner--info")?.textContent).toContain("€30.00");
  });

  it("is not asked for after a refund on a paid order", () => {
    const page = renderPage({ ...due, balanceStatusCssClass: "balanced", balanceStatusLabel: "" });
    expect(page.querySelector(".summary-row.balance")).toBeNull();
    expect(page.querySelector(".status-banner--info")).toBeNull();
    expect(page.textContent).not.toContain("30.00");
  });
});
