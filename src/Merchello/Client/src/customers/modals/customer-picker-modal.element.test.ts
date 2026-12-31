import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { CustomerListItemDto } from "@customers/types/customer.types.js";

const searchCustomersForSegmentMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(): void {}
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    searchCustomersForSegment: (...args: unknown[]) => searchCustomersForSegmentMock(...args),
  },
}));

if (typeof HTMLElement !== "undefined") {
  HTMLElement.prototype.attachInternals = function () {
    return {
      setFormValue: () => {},
      setValidity: () => {},
      checkValidity: () => true,
      reportValidity: () => true,
      states: new Set(),
      form: null,
      labels: [],
      shadowRoot: null,
      validationMessage: "",
      validity: { valid: true },
      willValidate: false,
    } as unknown as ElementInternals;
  };
}

import { MerchelloCustomerPickerModalElement } from "@customers/modals/customer-picker-modal.element.js";

function makeCustomer(id: string, firstName: string, email: string, orderCount = 3): CustomerListItemDto {
  return {
    id,
    firstName,
    lastName: "User",
    email,
    phone: null,
    notes: null,
    taxExempt: false,
    taxExemptionNumber: null,
    memberKey: null,
    dateCreated: "2026-01-01T00:00:00Z",
    orderCount,
    tags: [],
    isFlagged: false,
    acceptsMarketing: false,
    hasAccountTerms: false,
    paymentTermsDays: null,
    creditLimit: null,
  };
}

describe("Phase 3 (P2-03): merchello-customer-picker-modal", () => {
  beforeEach(() => {
    searchCustomersForSegmentMock.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("uses singular headline in single-select mode, renders clean empty-catalog copy without empty quotes, and enforces table + keyboard standards", async () => {
    searchCustomersForSegmentMock.mockResolvedValueOnce({ data: { items: [] } });

    const el = new MerchelloCustomerPickerModalElement();
    el.data = { multiSelect: false };
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const layout = el.shadowRoot?.querySelector("umb-body-layout");
    expect(layout?.getAttribute("headline")).toBe("Select customer");

    const emptyText = el.shadowRoot?.querySelector(".empty-state")?.textContent?.trim();
    expect(emptyText).toBe("No customers found");
    expect(emptyText).not.toContain('""');

    // Now render populated results and test .table-container, .numeric-col, and Enter keyboard selection
    searchCustomersForSegmentMock.mockResolvedValueOnce({
      data: { items: [makeCustomer("c-1", "Alice", "alice@example.com", 7)] },
    });
    await (el as unknown as { _loadInitialCustomers(): Promise<void> })._loadInitialCustomers();
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".table-container uui-table")).not.toBeNull();
    expect(el.shadowRoot?.querySelector("uui-table-head-cell.numeric-col")).not.toBeNull();
    expect(el.shadowRoot?.querySelector("uui-table-cell.numeric-col")?.textContent?.trim()).toBe("7");

    const row = el.shadowRoot?.querySelector<HTMLElement>("uui-table-row[tabindex='0']");
    expect(row).not.toBeNull();
    row!.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }));
    await el.updateComplete;

    expect(row!.hasAttribute("selected")).toBe(true);
  });

  it("discards stale earlier initial load when a newer search resolves first", async () => {
    let resolveInitial!: (v: unknown) => void;
    let resolveSearch!: (v: unknown) => void;
    searchCustomersForSegmentMock
      .mockReturnValueOnce(new Promise((res) => (resolveInitial = res)))
      .mockReturnValueOnce(new Promise((res) => (resolveSearch = res)));

    const el = new MerchelloCustomerPickerModalElement();
    el.data = { multiSelect: true };
    document.body.appendChild(el);

    const access = el as unknown as {
      _searchTerm: string;
      _performSearch(): Promise<void>;
    };
    access._searchTerm = "bo";
    const searchPromise = access._performSearch();

    // Newer search finishes first
    resolveSearch({ data: { items: [makeCustomer("c-bob", "Bob", "bob@example.com")] } });
    await searchPromise;
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("bob@example.com");

    // Stale initial load resolves later and MUST be ignored
    resolveInitial({ data: { items: [makeCustomer("c-stale", "Stale", "stale@example.com")] } });
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("bob@example.com");
    expect(el.shadowRoot?.textContent).not.toContain("stale@example.com");
  });
});
