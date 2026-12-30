import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { CreateDraftOrderDto, DraftOrderDetailDto } from "@draft-orders/types/draft-order.types.js";

const { api, peek, open, onSubmit } = vi.hoisted(() => ({
  api: {
    getDraftOrders: vi.fn(),
    getDraftOrder: vi.fn(),
    updateDraftOrder: vi.fn(),
    convertDraftOrderPrices: vi.fn(),
    getLocalityCountries: vi.fn(),
    getLocalityRegions: vi.fn(),
    getSettings: vi.fn(),
  },
  peek: vi.fn(),
  open: vi.fn(),
  onSubmit: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  const text = (strings: TemplateStringsArray, ...values: unknown[]): string =>
    strings.reduce((all, part, index) => all + part + (typeof values[index] === "string" ? values[index] : ""), "");
  return {
    LitElement: class extends HTMLElement {
      readonly updateComplete = Promise.resolve();
      connectedCallback(): void {}
      disconnectedCallback(): void {}
      requestUpdate(): void {}
    },
    html: text,
    css: () => "",
    nothing: "",
    live: (value: unknown) => value,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) customElements.define(tagName, target);
      return target;
    },
    state: () => () => {},
    property: () => () => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: symbol, callback: (context: unknown) => void): void {
        callback(token.description === "modal" ? { open } : { peek, stay: vi.fn() });
      }
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("confirm"),
  UMB_DISCARD_CHANGES_MODAL: Symbol("discard"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("modal"),
  umbOpenModal: vi.fn(),
  UmbModalToken: class {},
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));
vi.mock("@stores/services/active-store.store.js", () => ({ MERCHELLO_STORE_CHANGED_EVENT: "merchello:store-changed" }));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));
vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

import { MerchelloDraftOrdersListElement } from "@draft-orders/components/draft-orders-list.element.js";
import { formatDateTime } from "@shared/utils/formatting.js";

interface FormRow {
  name: string;
  unitPrice: number;
  unitPriceInput?: string;
}

interface TestAccess {
  _lineItems: FormRow[];
  _notes: string;
  _reserveInventoryMinutes: string;
  _storePricesIncludeTax: boolean | null;
  _openEditForm(draft: DraftOrderDetailDto): Promise<void>;
  _openProductPicker(): Promise<void>;
  _handleLinePriceInput(index: number, raw: string): void;
  _handleLinePriceCommit(index: number, raw: string): void;
  _handleSaveDraft(): Promise<void>;
  _renderPriceHints(line: FormRow): string;
  _renderHoldEnd(): string;
}

function createDraft(changes: Partial<DraftOrderDetailDto> = {}): DraftOrderDetailDto {
  return {
    id: "draft-1",
    draftNumber: "DRF-1",
    status: "Open",
    currencyCode: "USD",
    currencySymbol: "$",
    storeCurrencyCode: "GBP",
    storeCurrencySymbol: "£",
    shippingSameAsBilling: true,
    billingAddress: { name: "Buyer", countryCode: "GB" },
    lineItems: [{ id: "line-1", productId: "machine", name: "Machine", quantity: 1, unitPrice: 10, isTaxable: true, taxRate: 20 }],
    ...changes,
  } as unknown as DraftOrderDetailDto;
}

describe("MerchelloDraftOrdersListElement prices and stock holds", () => {
  let element: TestAccess;

  beforeEach(() => {
    vi.clearAllMocks();
    open.mockReturnValue({ onSubmit });
    onSubmit.mockResolvedValue({ selections: [{ productId: "mug", name: "Mug", price: 100 }] });
    api.getDraftOrders.mockResolvedValue({ data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 1 } });
    api.getLocalityCountries.mockResolvedValue({ data: [] });
    api.getLocalityRegions.mockResolvedValue({ data: [] });
    api.getSettings.mockResolvedValue({ data: { currencyCode: "GBP", currencySymbol: "£" } });
    api.updateDraftOrder.mockResolvedValue({ data: createDraft() });
    api.convertDraftOrderPrices.mockResolvedValue({ data: { currencyCode: "USD", prices: [125] } });
    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    element = target as unknown as TestAccess;
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  async function save(): Promise<CreateDraftOrderDto> {
    await element._handleSaveDraft();
    return api.updateDraftOrder.mock.lastCall![1] as CreateDraftOrderDto;
  }

  it("shows a picked product in the currency of the draft order, and sends the price of the catalogue with its currency", async () => {
    await element._openEditForm(createDraft());
    await element._openProductPicker();

    expect(api.convertDraftOrderPrices).toHaveBeenCalledWith("draft-1", { currencyCode: "GBP", prices: [100] });
    const { config } = (open.mock.calls[0][2] as { data: { config: Record<string, string> } }).data;
    expect(config).toMatchObject({ currencyCode: "GBP", currencySymbol: "£" });
    expect(config.pricingNote).toContain("GBP");
    expect(config.pricingNote).toContain("USD");
    expect(element._lineItems[1]).toMatchObject({ name: "Mug", unitPrice: 125, unitPriceInput: "125" });
    expect(element._renderPriceHints(element._lineItems[1])).toContain("100");

    // Leaving the field without typing is not a change
    element._handleLinePriceCommit(1, "125");
    const { lineItems } = await save();
    expect(lineItems[1]).toMatchObject({ name: "Mug", unitPrice: 100, unitPriceCurrencyCode: "GBP" });
    expect(lineItems[1]).not.toHaveProperty("cataloguePrice");
    expect(lineItems[0]).not.toHaveProperty("unitPriceCurrencyCode");
  });

  it("sends a price that staff typed as it is", async () => {
    await element._openEditForm(createDraft());
    await element._openProductPicker();
    element._handleLinePriceInput(1, "120");
    element._handleLinePriceCommit(1, "120");

    expect(element._renderPriceHints(element._lineItems[1])).not.toContain("100");
    const { lineItems } = await save();
    expect(lineItems[1].unitPrice).toBe(120);
    expect(lineItems[1]).not.toHaveProperty("unitPriceCurrencyCode");
  });

  it("adds nothing and says why when the price cannot be converted", async () => {
    api.convertDraftOrderPrices.mockResolvedValue({ error: new Error("There is no exchange rate for GBP to USD now.") });
    await element._openEditForm(createDraft());
    await element._openProductPicker();

    expect(element._lineItems.map((line) => line.name)).toEqual(["Machine"]);
    expect(peek).toHaveBeenCalledWith("danger", {
      data: expect.objectContaining({ message: "There is no exchange rate for GBP to USD now." }) as unknown,
    });
  });

  it("asks for no conversion when the draft order is in the currency of the store", async () => {
    await element._openEditForm(createDraft({ currencyCode: "GBP", currencySymbol: "£" }));
    await element._openProductPicker();

    expect(api.convertDraftOrderPrices).not.toHaveBeenCalled();
    expect(element._lineItems[1]).toMatchObject({ unitPrice: 100, unitPriceInput: "100" });
    expect((await save()).lineItems[1]).not.toHaveProperty("unitPriceCurrencyCode");
  });

  it("marks only a price that does not follow the store, and leaves what it means to the server", async () => {
    const lines = [true, false, null].map((pricesIncludeTax, index) => ({ ...createDraft().lineItems[0], id: `line-${index}`, pricesIncludeTax }));
    await element._openEditForm(createDraft({ lineItems: lines }));
    element._storePricesIncludeTax = true;
    expect(element._lineItems.map((line) => /tax/i.test(element._renderPriceHints(line)))).toEqual([false, true, false]);
    element._storePricesIncludeTax = false;
    expect(element._lineItems.map((line) => /tax/i.test(element._renderPriceHints(line)))).toEqual([true, false, false]);

    for (const line of (await save()).lineItems) {
      expect(line).not.toHaveProperty("pricesIncludeTax");
      expect(line).not.toHaveProperty("savedPricesIncludeTax");
    }
  });

  it("keeps the end of a stock hold unless staff enter minutes", async () => {
    const end = "2027-01-06T10:00:00Z";
    await element._openEditForm(createDraft({ reserveInventory: true, reserveInventoryUntilUtc: end }));
    expect(element._renderHoldEnd()).toContain(formatDateTime(end));
    element._notes = "Call before delivery";
    expect(await save()).toMatchObject({ reserveInventory: true, reserveInventoryMinutes: null });

    await element._openEditForm(createDraft({ reserveInventory: true, reserveInventoryUntilUtc: end }));
    element._reserveInventoryMinutes = "120";
    expect(element._renderHoldEnd()).toBe("");
    expect(await save()).toMatchObject({ reserveInventory: true, reserveInventoryMinutes: 120 });
  });
});
