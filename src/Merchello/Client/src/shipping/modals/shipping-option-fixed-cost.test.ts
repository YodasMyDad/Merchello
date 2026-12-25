import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getShippingOption: vi.fn(),
  getWarehouses: vi.fn(),
  createShippingOption: vi.fn(),
  updateShippingOption: vi.fn(),
  batchUpsertShippingCosts: vi.fn(),
  addServiceRegionsBatch: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({
      strings: [...strings],
      values,
    }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
    LitElement: TestLitElement,
  };
});

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
  UmbModalBaseElement: class extends HTMLElement {
    data: unknown;
    value: unknown;
    modalContext = { setValue: vi.fn(), submit: vi.fn(), reject: vi.fn() };
    consumeContext(): void {}
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@localization/components/simple-translation-panel.element.js", () => ({}));
vi.mock("@shared/components/load-error.element.js", () => ({}));

import { MerchelloShippingOptionDetailModalElement } from "@shipping/modals/shipping-option-detail-modal.element.js";

describe("shipping option detail modal - FixedCost null preservation and Advanced Mode load", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getWarehouses.mockResolvedValue({
      data: [{ id: "wh-1", name: "UK Warehouse" }],
    });
    apiMocks.createShippingOption.mockResolvedValue({
      data: {
        id: "opt-new",
        name: "Standard International",
        warehouseId: "wh-1",
        fixedCost: null,
        daysFrom: 2,
        daysTo: 11,
        isNextDay: false,
        isEnabled: true,
        providerKey: "flat-rate",
        costs: [],
        weightTiers: [],
        priceTiers: [],
        quantityTiers: [],
        excludedRegions: [],
        postcodeRules: [],
      },
    });
    apiMocks.updateShippingOption.mockResolvedValue({
      data: {
        id: "opt-1",
        name: "Standard International",
        warehouseId: "wh-1",
        fixedCost: null,
        daysFrom: 2,
        daysTo: 11,
        isNextDay: false,
        isEnabled: true,
        providerKey: "flat-rate",
        costs: [],
        weightTiers: [],
        priceTiers: [],
        quantityTiers: [],
        excludedRegions: [],
        postcodeRules: [],
      },
    });
  });

  it("keeps fixedCost null (never coerces to 0) when creating a destination-only flat-rate option", async () => {
    const element = new MerchelloShippingOptionDetailModalElement();
    element.data = { warehouseId: "wh-1" };
    element.connectedCallback();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    expect(state._fixedCostInput).toBe("");
    state._name = "Standard International";
    state._daysFrom = 2;
    state._daysTo = 11;

    await (element as unknown as { _save: () => Promise<void> })._save();

    expect(apiMocks.createShippingOption).toHaveBeenCalledTimes(1);
    const payload = apiMocks.createShippingOption.mock.calls[0][0];
    expect(payload.fixedCost).toBeNull();
  });

  it("preserves null fixedCost when editing an option opened by optionId (Advanced Mode) and re-saving", async () => {
    apiMocks.getShippingOption.mockResolvedValueOnce({
      data: {
        id: "opt-1",
        name: "Standard International",
        warehouseId: "wh-1",
        fixedCost: null,
        daysFrom: 2,
        daysTo: 11,
        isNextDay: false,
        allowsDeliveryDateSelection: false,
        isDeliveryDateGuaranteed: false,
        isEnabled: true,
        providerKey: "flat-rate",
        costs: [{ id: "c-1", countryCode: "DE", cost: 10 }],
        weightTiers: [],
        priceTiers: [],
        quantityTiers: [],
        excludedRegions: [],
        postcodeRules: [],
      },
    });

    const element = new MerchelloShippingOptionDetailModalElement();
    element.data = { optionId: "opt-1", warehouseId: "wh-1" };
    element.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    expect(apiMocks.getShippingOption).toHaveBeenCalledWith("opt-1");
    expect(state._fixedCostInput).toBe("");
    expect(state._name).toBe("Standard International");

    await (element as unknown as { _save: () => Promise<void> })._save();

    expect(apiMocks.updateShippingOption).toHaveBeenCalledTimes(1);
    const [optionId, payload] = apiMocks.updateShippingOption.mock.calls[0];
    expect(optionId).toBe("opt-1");
    expect(payload.fixedCost).toBeNull();
  });

  it("preserves explicit 0 fixedCost for Free Shipping fallback and clears to null when emptied", async () => {
    apiMocks.getShippingOption.mockResolvedValueOnce({
      data: {
        id: "opt-2",
        name: "Free UK Delivery",
        warehouseId: "wh-1",
        fixedCost: 0,
        daysFrom: 1,
        daysTo: 3,
        isNextDay: false,
        allowsDeliveryDateSelection: false,
        isDeliveryDateGuaranteed: false,
        isEnabled: true,
        providerKey: "flat-rate",
        costs: [],
        weightTiers: [],
        priceTiers: [],
        quantityTiers: [],
        excludedRegions: [],
        postcodeRules: [],
      },
    });

    const element = new MerchelloShippingOptionDetailModalElement();
    element.data = { optionId: "opt-2", warehouseId: "wh-1" };
    element.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    expect(state._fixedCostInput).toBe("0");

    await (element as unknown as { _save: () => Promise<void> })._save();
    expect(apiMocks.updateShippingOption.mock.calls[0][1].fixedCost).toBe(0);

    // Clearing the field switches to null (no fallback)
    state._fixedCostInput = "";
    await (element as unknown as { _save: () => Promise<void> })._save();
    expect(apiMocks.updateShippingOption.mock.calls[1][1].fixedCost).toBeNull();
  });

  it("normalizes legacy day-name AllowedDaysOfWeek values into numeric weekday strings", async () => {
    apiMocks.getShippingOption.mockResolvedValueOnce({
      data: {
        id: "opt-3",
        name: "Weekday Courier",
        warehouseId: "wh-1",
        fixedCost: 9.99,
        daysFrom: 1,
        daysTo: 2,
        isNextDay: false,
        allowsDeliveryDateSelection: true,
        allowedDaysOfWeek: "Mon,Tue,Wed,Thu,Fri",
        isDeliveryDateGuaranteed: false,
        isEnabled: true,
        providerKey: "flat-rate",
        costs: [],
        weightTiers: [],
        priceTiers: [],
        quantityTiers: [],
        excludedRegions: [],
        postcodeRules: [],
      },
    });

    const element = new MerchelloShippingOptionDetailModalElement();
    element.data = { optionId: "opt-3", warehouseId: "wh-1" };
    element.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    expect(state._allowedDaysOfWeek).toBe("1,2,3,4,5");
  });
});
