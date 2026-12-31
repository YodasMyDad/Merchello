import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

type ApiMock = ReturnType<typeof vi.fn>;

const { api } = vi.hoisted(() => {
  const mocks: Record<string, ApiMock> = {};
  return {
    api: new Proxy(mocks, {
      get: (target, name: string) => (target[name] ??= vi.fn(async () => ({ data: [] }))),
    }),
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext = { submit: vi.fn(), reject: vi.fn(), setValue: vi.fn() };
      consumeContext(): void {}
      observe(): void {}
      _submitModal(): void {}
      _rejectModal(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/sorter", () => ({
  UmbSorterController: class {
    setModel(): void {}
  },
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: async () => ({}),
  getCurrencySymbol: () => "£",
  getCurrencyCode: () => "GBP",
  getMeasurementSystem: () => "Metric",
}));

vi.mock("@localization/components/simple-translation-panel.element.js", () => ({}));

import "@tax/modals/tax-provider-config-modal.element.js";
import "@tax/modals/tax-group-modal.element.js";
import "@tax/modals/tax-rate-modal.element.js";
import "@tax/modals/shipping-tax-override-modal.element.js";
import "@exchange-rate-providers/modals/exchange-rate-provider-config-modal.element.js";
import "@address-lookup-providers/modals/address-lookup-provider-config-modal.element.js";
import "@reviews/modals/review-provider-config-modal.element.js";
import "@payment-providers/modals/payment-provider-config-modal.element.js";
import "@payment-providers/modals/payment-methods-config-modal.element.js";
import "@payment-providers/modals/payment-method-edit-modal.element.js";
import "@fulfilment-providers/modals/fulfilment-provider-config-modal.element.js";
import "@shipping/modals/shipping-provider-config-modal.element.js";
import "@shipping/modals/shipping-option-detail-modal.element.js";
import "@shipping/modals/shipping-cost-modal.element.js";
import "@shipping/modals/shipping-weight-tier-modal.element.js";
import "@shipping/modals/shipping-postcode-rule-modal.element.js";
import "@shipping/modals/shipping-destination-exclusion-modal.element.js";
import "@shipping/modals/test-provider-modal.element.js";
import type { ProviderSettingsScopeDto } from "@shared/types/provider-settings-scope.types.js";

const FIELDS = [
  { key: "merchantId", label: "Merchant ID", fieldType: "Text", isRequired: true, isSensitive: false },
  { key: "apiKey", label: "API Key", fieldType: "Password", isRequired: true, isSensitive: true },
  { key: "note", label: "Note", fieldType: "Text", isRequired: false, isSensitive: false },
];

const USES_GLOBAL: ProviderSettingsScopeDto = {
  isStoreOverride: true,
  usesGlobalConfiguration: true,
  hasGlobalConfiguration: true,
  globalConfigurationKeys: ["merchantId", "apiKey"],
  missingConfigurationFields: [],
};

const USES_OWN: ProviderSettingsScopeDto = {
  ...USES_GLOBAL,
  usesGlobalConfiguration: false,
};

const OWN_VALUES = { merchantId: "store-merchant", apiKey: "********" };

type Modal = HTMLElement & { data: unknown; updateComplete: Promise<boolean> };

interface ConfigModalCase {
  name: string;
  tag: string;
  fields: string;
  save: string;
  data: (scope: ProviderSettingsScopeDto, configuration?: Record<string, string>) => unknown;
}

const settingsOnly = (scope: ProviderSettingsScopeDto, configuration?: Record<string, string>): unknown => ({
  provider: { alias: "acme", displayName: "Acme", ...scope, configuration },
});

const CONFIG_MODALS: ConfigModalCase[] = [
  {
    name: "tax",
    tag: "merchello-tax-provider-config-modal",
    fields: "getTaxProviderFields",
    save: "saveTaxProviderSettings",
    data: settingsOnly,
  },
  {
    name: "exchange rate",
    tag: "merchello-exchange-rate-provider-config-modal",
    fields: "getExchangeRateProviderFields",
    save: "saveExchangeRateProviderSettings",
    data: settingsOnly,
  },
  {
    name: "address lookup",
    tag: "merchello-address-lookup-provider-config-modal",
    fields: "getAddressLookupProviderFields",
    save: "saveAddressLookupProviderSettings",
    data: settingsOnly,
  },
  {
    name: "review",
    tag: "merchello-review-provider-config-modal",
    fields: "getReviewProviderFields",
    save: "saveReviewProviderSettings",
    data: settingsOnly,
  },
  {
    name: "payment",
    tag: "merchello-payment-provider-config-modal",
    fields: "getPaymentProviderFields",
    save: "updatePaymentProvider",
    data: (scope, configuration) => ({
      provider: { alias: "acme", displayName: "Acme" },
      setting: { id: "row-1", displayName: "Acme", isEnabled: true, isTestMode: false, ...scope, configuration },
    }),
  },
  {
    name: "shipping",
    tag: "merchello-shipping-provider-config-modal",
    fields: "getShippingProviderFields",
    save: "updateShippingProvider",
    data: (scope, configuration) => ({
      provider: { key: "acme", displayName: "Acme" },
      configuration: { id: "row-1", displayName: "Acme", isEnabled: true, ...scope, configuration },
    }),
  },
  {
    name: "fulfilment",
    tag: "merchello-fulfilment-provider-config-modal",
    fields: "getFulfilmentProviderFields",
    save: "updateFulfilmentProvider",
    data: (scope, configuration) => {
      api.getFulfilmentProviderConfiguration.mockResolvedValue({
        data: { id: "row-1", displayName: "Acme", isEnabled: true, inventorySyncMode: 0, ...scope, configuration },
      });
      return {
        provider: { key: "acme", displayName: "Acme" },
        configured: { configurationId: "row-1", displayName: "Acme", isEnabled: true, inventorySyncMode: 0 },
      };
    },
  },
];

async function settle(element: Modal): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
    await element.updateComplete;
  }
}

async function open(tag: string, data: unknown): Promise<Modal> {
  const element = document.createElement(tag) as Modal;
  element.data = data;
  document.body.appendChild(element);
  await settle(element);
  return element;
}

function saveButton(element: Modal): HTMLElement {
  const buttons = element.shadowRoot!.querySelectorAll<HTMLElement>("uui-button[look='primary'][color='positive']");
  return buttons[buttons.length - 1];
}

async function clickSave(element: Modal): Promise<void> {
  const form = element.shadowRoot!.querySelector("#review-provider-config-form");
  if (form) {
    form.dispatchEvent(new Event("submit", { cancelable: true }));
  } else {
    saveButton(element).dispatchEvent(new Event("click"));
  }
  await settle(element);
}

function source(element: Modal): Modal {
  return element.shadowRoot!.querySelector<Modal>("merchello-provider-settings-source")!;
}

async function toggleSource(element: Modal, checked: boolean): Promise<void> {
  const toggle = source(element).shadowRoot!.querySelector("uui-toggle") as HTMLElement & { checked: boolean };
  toggle.checked = checked;
  toggle.dispatchEvent(new Event("change"));
  await settle(element);
}

async function type(element: Modal, label: string, value: string): Promise<void> {
  const input = element.shadowRoot!.querySelector<HTMLInputElement>(`uui-input[label="${label}"]`)!;
  input.value = value;
  input.dispatchEvent(new Event("input"));
  await settle(element);
}

function retry(element: Modal): void {
  element
    .shadowRoot!.querySelector("merchello-load-error")!
    .shadowRoot!.querySelector("uui-button")!
    .dispatchEvent(new Event("click"));
}

beforeEach(() => {
  for (const modal of CONFIG_MODALS) {
    api[modal.fields].mockReset().mockResolvedValue({ data: FIELDS });
    api[modal.save].mockReset().mockResolvedValue({ data: {} });
  }
});

afterEach(() => {
  document.body.innerHTML = "";
});

describe.each(CONFIG_MODALS)("$name provider settings in a store", (modal) => {
  it("shows which settings are global, without their values, and saves without sending any", async () => {
    // Values that must not show up even if an answer contained them.
    const element = await open(modal.tag, modal.data(USES_GLOBAL, { merchantId: "global-merchant", apiKey: "********" }));

    const items = [...source(element).shadowRoot!.querySelectorAll("li")].map((li) =>
      li.textContent!.replace(/\s+/g, " ").trim(),
    );
    expect(items).toEqual(["Merchant ID From global settings", "API Key From global settings", "Note Not set"]);
    expect(element.shadowRoot!.querySelector('uui-input[label="API Key"]')).toBeNull();
    expect(element.shadowRoot!.innerHTML + source(element).shadowRoot!.innerHTML).not.toContain("global-merchant");

    await clickSave(element);

    const request = api[modal.save].mock.calls[0][1];
    expect(request.useGlobalConfiguration).toBe(true);
    expect(request.configuration).toBeUndefined();
    expect(request.isTestMode).toBeUndefined();
  });

  it("asks for a complete set of its own when the global settings are switched off", async () => {
    const element = await open(modal.tag, modal.data(USES_GLOBAL));
    await toggleSource(element, false);

    await clickSave(element);
    expect(api[modal.save]).not.toHaveBeenCalled();

    await type(element, "Merchant ID", "store-merchant");
    await type(element, "API Key", "store-key");
    await clickSave(element);

    const request = api[modal.save].mock.calls[0][1];
    expect(request.useGlobalConfiguration).toBe(false);
    expect(request.configuration).toMatchObject({ merchantId: "store-merchant", apiKey: "store-key" });
  });

  it("never sends a masked secret, and goes back to the global settings on request", async () => {
    const element = await open(modal.tag, modal.data(USES_OWN, OWN_VALUES));
    await clickSave(element);

    const kept = api[modal.save].mock.calls[0][1];
    expect(kept.useGlobalConfiguration).toBe(false);
    expect(kept.configuration).toEqual({ merchantId: "store-merchant", apiKey: "", note: "" });

    await toggleSource(element, true);
    await clickSave(element);
    expect(api[modal.save].mock.calls[1][1].useGlobalConfiguration).toBe(true);
    expect(api[modal.save].mock.calls[1][1].configuration).toBeUndefined();
  });

  it("warns when the store's own settings are not complete", async () => {
    const element = await open(
      modal.tag,
      modal.data({ ...USES_OWN, missingConfigurationFields: ["API Key"] }, { merchantId: "store-merchant" }),
    );

    expect(source(element).shadowRoot!.querySelector(".incomplete")?.textContent).toContain("API Key");
  });

  it("says when the store runs on defaults that differ from the global settings, and keeps them on request", async () => {
    const element = await open(modal.tag, modal.data({ ...USES_OWN, needsSettingsChoice: true }, OWN_VALUES));

    const root = source(element).shadowRoot!;
    expect(root.querySelector(".unclear")?.textContent).toContain("does not use the global settings");
    expect((root.querySelector("uui-toggle") as HTMLElement & { checked: boolean }).checked).toBe(false);
    expect(root.querySelector(".unreadable")).toBeNull();

    await clickSave(element);
    expect(api[modal.save].mock.calls[0][1].useGlobalConfiguration).toBe(false);
  });

  it("says when the stored settings cannot be read, and asks for them again", async () => {
    const element = await open(modal.tag, modal.data({ ...USES_OWN, hasUnreadableConfiguration: true }));

    expect(source(element).shadowRoot!.querySelector(".unreadable")?.textContent).toContain("cannot be read");
    await clickSave(element);
    expect(api[modal.save]).not.toHaveBeenCalled();
  });

  it("offers no global settings where there are none, and sends no choice", async () => {
    const element = await open(modal.tag, modal.data({ isStoreOverride: false }, OWN_VALUES));
    expect(source(element).shadowRoot!.querySelector("uui-toggle")).toBeNull();

    await clickSave(element);
    expect(api[modal.save].mock.calls[0][1]).not.toHaveProperty("useGlobalConfiguration");
  });

  it("shows an error with Retry and does not save when the settings could not be loaded", async () => {
    api[modal.fields].mockResolvedValueOnce({ error: new Error("Server unavailable") });
    const element = await open(modal.tag, modal.data(USES_OWN, OWN_VALUES));

    expect(element.shadowRoot!.querySelector("merchello-load-error")!.shadowRoot!.textContent).toContain("Server unavailable");
    expect(element.shadowRoot!.querySelector("uui-input")).toBeNull();
    expect(saveButton(element).hasAttribute("disabled")).toBe(true);
    await clickSave(element);
    expect(api[modal.save]).not.toHaveBeenCalled();

    retry(element);
    await settle(element);
    expect(element.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
    expect(saveButton(element).hasAttribute("disabled")).toBe(false);
    await clickSave(element);
    expect(api[modal.save].mock.calls[0][1].configuration.merchantId).toBe("store-merchant");
  });
});

describe("payment test mode in a store", () => {
  const payment = CONFIG_MODALS.find((modal) => modal.name === "payment")!;

  it("follows the global settings, and can be chosen for the store's own", async () => {
    const element = await open(payment.tag, payment.data(USES_GLOBAL));
    expect(element.shadowRoot!.querySelector("#isTestMode")).toBeNull();
    expect(element.shadowRoot!.querySelector("#testModeFromGlobal")).not.toBeNull();

    await toggleSource(element, false);
    expect(element.shadowRoot!.querySelector("#isTestMode")).not.toBeNull();
  });
});

describe("manual tax provider in a store", () => {
  const manual = { provider: { alias: "manual", displayName: "Manual", ...USES_GLOBAL } };

  async function openShippingTab(): Promise<Modal> {
    api.getTaxProviderFields.mockResolvedValue({
      data: [
        { key: "isShippingTaxable", label: "Tax Shipping", fieldType: "Checkbox", isRequired: false, isSensitive: false },
        { key: "shippingTaxGroupId", label: "Shipping Tax Group", fieldType: "Select", isRequired: false, isSensitive: false },
      ],
    });
    const element = await open("merchello-tax-provider-config-modal", manual);
    element.shadowRoot!.querySelectorAll("uui-tab")[1].dispatchEvent(new Event("click"));
    await settle(element);
    return element;
  }

  it("hides the shipping tax settings while the global ones are used", async () => {
    const element = await openShippingTab();
    expect(element.shadowRoot!.querySelector("uui-checkbox")).toBeNull();

    await toggleSource(element, false);
    expect(element.shadowRoot!.querySelector("uui-checkbox")).not.toBeNull();
  });

  it.each(["getTaxGroups", "getShippingTaxOverrides"])("does not save when %s failed", async (call) => {
    api[call].mockResolvedValueOnce({ error: new Error("Lists unavailable") });
    const element = await openShippingTab();
    expect(saveButton(element).hasAttribute("disabled")).toBe(true);

    retry(element);
    await settle(element);
    expect(element.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
    expect(saveButton(element).hasAttribute("disabled")).toBe(false);
  });
});

describe("modals that load lists or a stored item", () => {
  const cases = [
    { tag: "merchello-shipping-option-detail-modal", call: "getShippingOption", data: { optionId: "o1", warehouseId: "w1" }, answer: { id: "o1", name: "Standard", warehouseId: "w1", daysFrom: 1, daysTo: 3 } },
    { tag: "merchello-shipping-option-detail-modal", call: "getWarehouses", data: {}, answer: [] },
    { tag: "merchello-shipping-cost-modal", call: "getAvailableDestinationsForWarehouse", data: { warehouseId: "w1", cost: { id: "c1", countryCode: "GB", cost: 5 } }, answer: [{ code: "GB", name: "United Kingdom" }] },
    { tag: "merchello-shipping-cost-modal", call: "getAvailableRegionsForWarehouse", data: { warehouseId: "w1", cost: { id: "c1", countryCode: "GB", regionCode: "SCT", cost: 5 } }, answer: [] },
    { tag: "merchello-shipping-weight-tier-modal", call: "getCountries", data: { tier: { id: "t1", countryCode: "GB", minWeightKg: 1, surcharge: 2 } }, answer: [] },
    { tag: "merchello-shipping-weight-tier-modal", call: "getLocalityRegions", data: { tier: { id: "t1", countryCode: "GB", minWeightKg: 1, surcharge: 2 } }, answer: [] },
    { tag: "merchello-shipping-postcode-rule-modal", call: "getCountries", data: { rule: { id: "r1", countryCode: "GB", pattern: "IM*", matchType: "Prefix", action: "Block", surcharge: 0 } }, answer: [] },
    { tag: "merchello-shipping-destination-exclusion-modal", call: "getCountries", data: { exclusion: { countryCode: "GB" } }, answer: [] },
    { tag: "merchello-shipping-destination-exclusion-modal", call: "getLocalityRegions", data: { exclusion: { countryCode: "GB" } }, answer: [] },
    { tag: "merchello-shipping-tax-override-modal", call: "getTaxGroups", data: { override: { id: "x1", countryCode: "GB" } }, answer: [] },
    { tag: "merchello-shipping-tax-override-modal", call: "getLocalityCountries", data: { override: { id: "x1", countryCode: "GB" } }, answer: [] },
    { tag: "merchello-tax-rate-modal", call: "getLocalityCountries", data: { taxGroupId: "g1", rate: { id: "x1", countryCode: "GB", taxPercentage: 20 } }, answer: [] },
    { tag: "merchello-tax-group-modal", call: "getTaxGroupRates", data: { taxGroup: { id: "g1", name: "Standard", taxPercentage: 20 } }, answer: [] },
  ];

  it.each(cases)("$tag blocks Save until $call has succeeded", async ({ tag, call, data, answer }) => {
    api[call].mockResolvedValue({ data: answer });
    api[call].mockResolvedValueOnce({ error: new Error("Server unavailable") });
    const element = await open(tag, data);

    expect(element.shadowRoot!.querySelector("merchello-load-error")).not.toBeNull();
    expect(saveButton(element).hasAttribute("disabled")).toBe(true);

    retry(element);
    await settle(element);
    expect(element.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
    expect(saveButton(element).hasAttribute("disabled")).toBe(false);
  });

  it("blocks a payment method fee, and nothing else, until the tax groups have loaded", async () => {
    const tag = "merchello-payment-method-edit-modal";
    const method = { methodAlias: "cards", displayName: "Cards", feeType: 1, feeAmount: 2, feeTaxGroupId: "g1" };
    api.updatePaymentMethodSetting.mockResolvedValue({ data: {} });
    api.getTaxGroups.mockResolvedValue({ data: [{ id: "g1", name: "Standard", taxPercentage: 20 }] });
    api.getTaxGroups.mockResolvedValueOnce({ error: new Error("Server unavailable") });

    const element = await open(tag, { providerSettingId: "row-1", method });
    expect(saveButton(element).hasAttribute("disabled")).toBe(true);
    await clickSave(element);
    expect(api.updatePaymentMethodSetting).not.toHaveBeenCalled();

    retry(element);
    await settle(element);
    expect(element.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
    await clickSave(element);
    expect(api.updatePaymentMethodSetting.mock.calls[0][2].feeTaxGroupId).toBe("g1");

    api.getTaxGroups.mockResolvedValueOnce({ error: new Error("Forbidden") });
    const withoutFee = await open(tag, { providerSettingId: "row-1", method: { ...method, feeType: 0 } });
    expect(withoutFee.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
    expect(saveButton(withoutFee).hasAttribute("disabled")).toBe(false);
  });

  it("does not replace a shipping option that never loaded", async () => {
    api.getShippingOption.mockResolvedValue({ error: new Error("Server unavailable") });
    const element = await open("merchello-shipping-option-detail-modal", {
      optionId: "o1",
      warehouseId: "w1",
      option: { id: "o1", name: "Standard" },
    });
    (element as unknown as { _name: string })._name = "Standard";

    saveButton(element).dispatchEvent(new Event("click"));
    await settle(element);

    expect(api.updateShippingOption).not.toHaveBeenCalled();
    expect(api.createShippingOption).not.toHaveBeenCalled();
  });

  it("lets staff retry the payment method list and the shipping test data", async () => {
    api.getPaymentProviderMethods.mockResolvedValueOnce({ error: new Error("Server unavailable") });
    const methods = await open("merchello-payment-methods-config-modal", { setting: { id: "s1", displayName: "Acme" } });
    retry(methods);
    await settle(methods);
    expect(api.getPaymentProviderMethods).toHaveBeenCalledTimes(2);
    expect(methods.shadowRoot!.querySelector("merchello-load-error")).toBeNull();

    api.getWarehousesList.mockResolvedValueOnce({ error: new Error("Server unavailable") });
    const test = await open("merchello-test-provider-modal", { configuration: { id: "c1", displayName: "Acme" } });
    expect(saveButton(test).hasAttribute("disabled")).toBe(true);
    retry(test);
    await settle(test);
    expect(test.shadowRoot!.querySelector("merchello-load-error")).toBeNull();
  });
});
