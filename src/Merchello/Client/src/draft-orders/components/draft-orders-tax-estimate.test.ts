import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DraftOrderDetailDto, DraftTaxEstimateDto } from "@draft-orders/types/draft-order.types.js";

const { api, peek, stay, onSubmit } = vi.hoisted(() => ({
  api: {
    getDraftOrders: vi.fn(),
    getDraftOrder: vi.fn(),
    updateDraftOrder: vi.fn(),
    generateDraftOrderPaymentLink: vi.fn(),
    convertDraftOrder: vi.fn(),
    getLocalityCountries: vi.fn(),
    getLocalityRegions: vi.fn(),
    getSettings: vi.fn(),
  },
  peek: vi.fn(),
  stay: vi.fn(),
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
        callback(token.description === "modal" ? { open: () => ({ onSubmit }) } : { peek, stay });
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

interface TestAccess {
  _selected: DraftOrderDetailDto | null;
  _openEditForm(draft: DraftOrderDetailDto): Promise<void>;
  _handleSaveDraft(): Promise<void>;
  _handleGeneratePaymentLink(): Promise<void>;
  _handleConvert(markAsPaid: boolean): Promise<void>;
  _renderTaxEstimate(estimate: DraftTaxEstimateDto): string;
}

const draft = {
  id: "draft-1",
  draftNumber: "DRF-1",
  status: "Open",
  formattedTotal: "£10.00",
  shippingSameAsBilling: true,
  billingAddress: { name: "Buyer", countryCode: "GB" },
  lineItems: [{ id: "line-1", name: "Stand", quantity: 1, unitPrice: 10, isTaxable: true, taxRate: 20 }],
} as unknown as DraftOrderDetailDto;

describe("MerchelloDraftOrdersListElement when the tax provider gives no answer", () => {
  let element: TestAccess;

  beforeEach(() => {
    vi.clearAllMocks();
    onSubmit.mockResolvedValue({});
    api.getDraftOrders.mockResolvedValue({ data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 1 } });
    api.getDraftOrder.mockResolvedValue({ data: draft });
    api.getLocalityCountries.mockResolvedValue({ data: [] });
    api.getLocalityRegions.mockResolvedValue({ data: [] });
    api.getSettings.mockResolvedValue({ data: {} });
    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    element = target as unknown as TestAccess;
    element._selected = draft;
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  const actions: Array<[string, () => Promise<void>]> = [
    ["save", async () => {
      await element._openEditForm(draft);
      await element._handleSaveDraft();
    }],
    ["payment link", () => element._handleGeneratePaymentLink()],
    ["convert", () => element._handleConvert(false)],
  ];

  function answer(warnings?: string[]): void {
    api.updateDraftOrder.mockResolvedValue({ data: { ...draft, warnings } });
    api.generateDraftOrderPaymentLink.mockResolvedValue({ data: { draftOrderId: draft.id, token: "t", paymentLinkUrl: "https://shop.test/t", warnings } });
    api.convertDraftOrder.mockResolvedValue({ data: { invoiceId: "invoice-1", invoiceNumber: "INV-1", total: 10, warnings } });
  }

  it.each(actions)("keeps the warnings of a %s on the screen", async (_name, act) => {
    answer(["The tax is an estimate.", "The link was withdrawn."]);

    await act();

    expect(stay).toHaveBeenCalledTimes(1);
    expect(stay).toHaveBeenCalledWith("warning", {
      data: { headline: "Please check", message: "The tax is an estimate. The link was withdrawn." },
    });
    expect(peek).toHaveBeenCalledWith("positive", expect.anything());
  });

  it.each(actions)("shows no warning after a %s without one", async (_name, act) => {
    for (const warnings of [undefined, []]) {
      answer(warnings);
      element._selected = draft;
      await act();
    }

    expect(stay).not.toHaveBeenCalled();
  });

  it("tells which rates the quote uses, or that its tax is not known yet", () => {
    expect(element._renderTaxEstimate({ message: "", rates: "Stand 20%, delivery 20%" })).toContain("Stand 20%, delivery 20%");
    expect(element._renderTaxEstimate({ message: "", rates: null })).toContain("The tax of this quote is not known yet");
  });
});
