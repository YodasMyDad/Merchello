import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";

const getWarehousesListMock = vi.fn();
const getCustomerSegmentsMock = vi.fn();
const getProductFeedsMock = vi.fn();
const getServerSideActionsMock = vi.fn();
const getAccessibleStoresMock = vi.fn();
const getCurrenciesMock = vi.fn();
const getCustomOrderStatusesMock = vi.fn();
const getPaymentProvidersMock = vi.fn();
const getAvailablePaymentProvidersMock = vi.fn();
const getPaymentLinkProvidersMock = vi.fn();
const getFulfilmentProviderConfigurationsMock = vi.fn();
const getAvailableFulfilmentProvidersMock = vi.fn();
const getExchangeRateProvidersMock = vi.fn();
const getAllCustomerTagsMock = vi.fn();
const getOrderMock = vi.fn();
const getFulfillmentOrderMock = vi.fn();
const getShipmentMock = vi.fn();
const getPaymentMock = vi.fn();
const getDiscountMock = vi.fn();
const getDraftOrderMock = vi.fn();
const getSubscriptionMock = vi.fn();
const getCustomerMock = vi.fn();
const getSupplierMock = vi.fn();
const getProductDetailMock = vi.fn();
const registeredValidators: Array<{ flag: string; check: () => boolean }> = [];

vi.mock("@umbraco-cms/backoffice/lit-element", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbLitElement: class extends LitElement {
      consumeContext(): void {
        // No-op in unit tests
      }
    },
  };
});

vi.mock("@umbraco-cms/backoffice/validation", () => ({
  UMB_VALIDATION_EMPTY_LOCALIZATION_KEY: "#validation_fieldEmpty",
  UmbFormControlMixin: <TBase extends CustomElementConstructor>(Base: TBase) =>
    class extends Base {
      value: string | undefined = undefined;
      addValidator(flag: string, _getMessage: () => string, check: () => boolean): void {
        registeredValidators.push({ flag, check });
      }
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: { type: "UmbModalManagerContext" },
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencySymbol: () => "£",
  getStoreSettings: () => Promise.resolve({}),
}));

vi.mock("@umbraco-cms/backoffice/event", () => ({
  UmbChangeEvent: class extends Event {
    constructor() {
      super("change", { bubbles: true, composed: true });
    }
  },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getWarehousesList: (...args: unknown[]) => getWarehousesListMock(...args),
    getCustomerSegments: (...args: unknown[]) => getCustomerSegmentsMock(...args),
    getProductFeeds: (...args: unknown[]) => getProductFeedsMock(...args),
    getServerSideActions: (...args: unknown[]) => getServerSideActionsMock(...args),
    getAccessibleStores: (...args: unknown[]) => getAccessibleStoresMock(...args),
    getCurrencies: (...args: unknown[]) => getCurrenciesMock(...args),
    getCustomOrderStatuses: (...args: unknown[]) => getCustomOrderStatusesMock(...args),
    getPaymentProviders: (...args: unknown[]) => getPaymentProvidersMock(...args),
    getAvailablePaymentProviders: (...args: unknown[]) => getAvailablePaymentProvidersMock(...args),
    getPaymentLinkProviders: (...args: unknown[]) => getPaymentLinkProvidersMock(...args),
    getFulfilmentProviderConfigurations: (...args: unknown[]) => getFulfilmentProviderConfigurationsMock(...args),
    getAvailableFulfilmentProviders: (...args: unknown[]) => getAvailableFulfilmentProvidersMock(...args),
    getExchangeRateProviders: (...args: unknown[]) => getExchangeRateProvidersMock(...args),
    getAllCustomerTags: (...args: unknown[]) => getAllCustomerTagsMock(...args),
    getOrder: (...args: unknown[]) => getOrderMock(...args),
    getFulfillmentOrder: (...args: unknown[]) => getFulfillmentOrderMock(...args),
    getShipment: (...args: unknown[]) => getShipmentMock(...args),
    getPayment: (...args: unknown[]) => getPaymentMock(...args),
    getDiscount: (...args: unknown[]) => getDiscountMock(...args),
    getDraftOrder: (...args: unknown[]) => getDraftOrderMock(...args),
    getSubscription: (...args: unknown[]) => getSubscriptionMock(...args),
    getCustomer: (...args: unknown[]) => getCustomerMock(...args),
    getSupplier: (...args: unknown[]) => getSupplierMock(...args),
    getProductDetail: (...args: unknown[]) => getProductDetailMock(...args),
  },
}));

import { MerchelloAutomateWarehousePickerElement } from "@automate/components/warehouse-picker-property-editor.element.js";
import { MerchelloAutomateCustomerSegmentPickerElement } from "@automate/components/customer-segment-picker-property-editor.element.js";
import { MerchelloAutomateProductFeedPickerElement } from "@automate/components/product-feed-picker-property-editor.element.js";
import { MerchelloAutomateServerSideActionPickerElement } from "@automate/components/server-side-action-picker-property-editor.element.js";
import { MerchelloAutomateStorePickerElement } from "@automate/components/store-picker-property-editor.element.js";
import { MerchelloAutomateCurrencyPickerElement } from "@automate/components/currency-picker-property-editor.element.js";
import { MerchelloAutomateOrderCustomStatusPickerElement } from "@automate/components/order-custom-status-picker-property-editor.element.js";
import { MerchelloAutomatePaymentProviderPickerElement } from "@automate/components/payment-provider-picker-property-editor.element.js";
import { MerchelloAutomateFulfilmentProviderPickerElement } from "@automate/components/fulfilment-provider-picker-property-editor.element.js";
import { MerchelloAutomateExchangeRateProviderPickerElement } from "@automate/components/exchange-rate-provider-picker-property-editor.element.js";
import { MerchelloAutomateCustomerTagPickerElement } from "@automate/components/customer-tag-picker-property-editor.element.js";
import { MerchelloAutomateInvoicePickerElement } from "@automate/components/invoice-picker-property-editor.element.js";
import { MerchelloAutomateOrderPickerElement } from "@automate/components/order-picker-property-editor.element.js";
import { MerchelloAutomateShipmentPickerElement } from "@automate/components/shipment-picker-property-editor.element.js";
import { MerchelloAutomatePaymentPickerElement } from "@automate/components/payment-picker-property-editor.element.js";
import { MerchelloAutomateDiscountPickerElement } from "@automate/components/discount-picker-property-editor.element.js";
import { MerchelloAutomateDraftOrderPickerElement } from "@automate/components/draft-order-picker-property-editor.element.js";
import { MerchelloAutomateSubscriptionPickerElement } from "@automate/components/subscription-picker-property-editor.element.js";
import { MerchelloAutomateCustomerPickerElement } from "@automate/components/customer-picker-property-editor.element.js";
import { MerchelloAutomateSupplierPickerElement } from "@automate/components/supplier-picker-property-editor.element.js";
import { MerchelloAutomateProductRootPickerElement } from "@automate/components/product-root-picker-property-editor.element.js";

function createConfig(map: Record<string, unknown>): UmbPropertyEditorConfigCollection {
  return {
    getValueByAlias: <T>(alias: string) => map[alias] as T,
  } as unknown as UmbPropertyEditorConfigCollection;
}

interface SelectElementWithOptions extends HTMLElement {
  options?: Array<{ name: string; value: string; selected?: boolean }>;
  value: string;
}

describe("Merchello Automate custom propertyEditorUi pickers", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    registeredValidators.length = 0;
    if (typeof HTMLElement.prototype.attachInternals !== "function") {
      HTMLElement.prototype.attachInternals = (() => ({
        setFormValue: () => {},
        setValidity: () => {},
        checkValidity: () => true,
        reportValidity: () => true,
      })) as unknown as typeof HTMLElement.prototype.attachInternals;
    }
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("WarehousePicker loads live warehouses, renders accessible uui-select, and emits change on selection", async () => {
    getWarehousesListMock.mockResolvedValue({
      data: [
        { id: "wh-2", name: "UK Hub", code: "UK", serviceRegionCount: 1, shippingOptionCount: 1, dateUpdated: "" },
        { id: "wh-1", name: "US East", code: "USE", serviceRegionCount: 1, shippingOptionCount: 1, dateUpdated: "" },
      ],
    });

    const el = new MerchelloAutomateWarehousePickerElement();
    el.config = createConfig({ allowEmpty: true, emptyLabel: "All warehouses" });
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getWarehousesListMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select).not.toBeNull();
    expect(select?.getAttribute("label")).toBe("Merchello warehouse");
    expect(select?.options?.map((o) => o.value)).toEqual(["", "wh-2", "wh-1"]);

    const changeSpy = vi.fn();
    el.addEventListener("change", changeSpy);
    select!.value = "wh-1";
    select!.dispatchEvent(new Event("change"));

    expect(el.value).toBe("wh-1");
    expect(changeSpy).toHaveBeenCalledTimes(1);
  });

  it("WarehousePicker shows explicit error state with Retry button on API error", async () => {
    getWarehousesListMock.mockResolvedValueOnce({
      error: new Error("Network unavailable"),
    });

    const el = new MerchelloAutomateWarehousePickerElement();
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getWarehousesListMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const alert = el.shadowRoot?.querySelector('[role="alert"]');
    expect(alert?.textContent).toContain("Network unavailable");
    expect(el.shadowRoot?.querySelector("uui-button")).not.toBeNull();
  });

  it("CustomerSegmentPicker filters to manual-only segments when configured", async () => {
    getCustomerSegmentsMock.mockResolvedValue({
      data: [
        { id: "seg-auto", name: "Big Spenders", segmentType: "Automated", isActive: true, isSystemSegment: false, memberCount: 5, description: null, dateCreated: "" },
        { id: "seg-man", name: "VIP Manual", segmentType: "Manual", isActive: true, isSystemSegment: false, memberCount: 2, description: null, dateCreated: "" },
      ],
    });

    const el = new MerchelloAutomateCustomerSegmentPickerElement();
    el.config = createConfig({ manualOnly: true });
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getCustomerSegmentsMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "seg-man"]);
    expect(select?.options?.[1].name).toContain("VIP Manual");
  });

  it("ProductFeedPicker loads product feeds with channel labels", async () => {
    getProductFeedsMock.mockResolvedValue({
      data: [
        {
          id: "feed-1",
          name: "Google UK",
          slug: "google-uk",
          isEnabled: true,
          channel: "google",
          channelLabel: "Google Shopping",
          format: "xml",
          formatLabel: "XML",
          supportsPromotions: true,
          endpointPath: "/feeds/google-uk",
          countryCode: "GB",
          currencyCode: "GBP",
          languageCode: "en",
          includeTaxInPrice: true,
          lastGeneratedUtc: null,
        },
      ],
    });

    const el = new MerchelloAutomateProductFeedPickerElement();
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getProductFeedsMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "feed-1"]);
    expect(select?.options?.[1].name).toBe("Google UK — Google Shopping");
  });

  it("ServerSideActionPicker lists server-side actions only and shows selected action description", async () => {
    getServerSideActionsMock.mockResolvedValue({
      data: [
        {
          key: "example.export-erp",
          displayName: "Export to ERP",
          category: "Order",
          behavior: "serverSide",
          description: "Pushes order payload to ERP.",
          sortOrder: 10,
          sidebarSize: "medium",
        },
        {
          key: "example.sidebar-only",
          displayName: "Open Sidebar",
          category: "Order",
          behavior: "sidebar",
          sortOrder: 20,
          sidebarSize: "medium",
        },
      ],
    });

    const el = new MerchelloAutomateServerSideActionPickerElement();
    el.value = "example.export-erp";
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getServerSideActionsMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "example.export-erp"]);
    expect(select?.options?.[1].selected).toBe(true);
    expect(el.shadowRoot?.querySelector(".picker-hint")?.textContent).toContain("Pushes order payload to ERP.");
  });

  it("StorePicker loads accessible stores with default first and emits change on selection", async () => {
    getAccessibleStoresMock.mockResolvedValue({
      data: {
        isMultiStore: true,
        canSwitchStores: true,
        canViewAllStores: true,
        defaultStoreId: "store-default",
        stores: [
          {
            id: "store-uk",
            storeKey: "uk-flagship",
            displayName: "UK Flagship",
            storeCurrencyCode: "GBP",
            storeCurrencySymbol: "£",
            defaultShippingCountry: "GB",
            storeMode: 0,
            isDefault: false,
            isActive: true,
            sortOrder: 1,
            domainCount: 1,
            restrictCatalogToAssignedProducts: false,
            restrictWarehousesToAssigned: false,
            allowedUserGroupKeys: [],
            dateCreatedUtc: "",
            dateUpdatedUtc: "",
          },
          {
            id: "store-default",
            storeKey: "default",
            displayName: "US Main",
            storeCurrencyCode: "USD",
            storeCurrencySymbol: "$",
            defaultShippingCountry: "US",
            storeMode: 1,
            isDefault: true,
            isActive: true,
            sortOrder: 0,
            domainCount: 0,
            restrictCatalogToAssignedProducts: false,
            restrictWarehousesToAssigned: false,
            allowedUserGroupKeys: [],
            dateCreatedUtc: "",
            dateUpdatedUtc: "",
          },
        ],
      },
    });

    const el = new MerchelloAutomateStorePickerElement();
    el.config = createConfig({ allowEmpty: true, emptyLabel: "All stores" });
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getAccessibleStoresMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.getAttribute("label")).toBe("Merchello store");
    expect(select?.options?.map((o) => o.value)).toEqual(["", "store-default", "store-uk"]);
    expect(select?.options?.[1].name).toBe("US Main (default · USD)");

    const changeSpy = vi.fn();
    el.addEventListener("change", changeSpy);
    select!.value = "store-uk";
    select!.dispatchEvent(new Event("change"));

    expect(el.value).toBe("store-uk");
    expect(changeSpy).toHaveBeenCalledTimes(1);
  });

  it("CurrencyPicker loads currencies sorted by ISO code and registers mandatory validation", async () => {
    getCurrenciesMock.mockResolvedValue({
      data: [
        { code: "USD", name: "US Dollar", symbol: "$", decimalPlaces: 2 },
        { code: "GBP", name: "British Pound", symbol: "£", decimalPlaces: 2 },
      ],
    });

    const el = new MerchelloAutomateCurrencyPickerElement();
    el.mandatory = true;
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getCurrenciesMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    expect(registeredValidators.some((v) => v.flag === "valueMissing" && v.check() === true)).toBe(true);
    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "GBP", "USD"]);
    expect(select?.options?.[1].name).toBe("GBP — British Pound (£)");
  });

  it("OrderCustomStatusPicker loads custom statuses and maps legacy GUID values cleanly", async () => {
    getCustomOrderStatusesMock.mockResolvedValue({
      data: [
        {
          id: "status-guid-1",
          alias: "awaiting-engraving",
          name: "Awaiting Engraving",
          colorHex: "#ff9900",
          mappedOrderStatus: 2,
          mappedOrderStatusLabel: "Processing",
          sortOrder: 1,
          isActive: true,
          dateCreated: "",
          dateUpdated: "",
        },
      ],
    });

    const el = new MerchelloAutomateOrderCustomStatusPickerElement();
    el.value = "status-guid-1";
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getCustomOrderStatusesMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "awaiting-engraving"]);
    expect(select?.options?.[1].selected).toBe(true);
  });

  it("PaymentProviderPicker supports paymentLinksOnly mode and merges configured + available providers", async () => {
    getPaymentLinkProvidersMock.mockResolvedValue({
      data: [{ alias: "stripe", displayName: "Stripe" }],
    });

    const linkEl = new MerchelloAutomatePaymentProviderPickerElement();
    linkEl.config = createConfig({ paymentLinksOnly: true, emptyLabel: "Default payment link provider" });
    document.body.appendChild(linkEl);
    await vi.waitFor(() => expect(getPaymentLinkProvidersMock).toHaveBeenCalledTimes(1));
    await linkEl.updateComplete;

    const linkSelect = linkEl.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(linkSelect?.options?.map((o) => o.value)).toEqual(["", "stripe"]);
    expect(linkSelect?.options?.[0].name).toBe("Default payment link provider");

    getPaymentProvidersMock.mockResolvedValue({
      data: [{ id: "1", providerAlias: "stripe", displayName: "Stripe", isEnabled: true }],
    });
    getAvailablePaymentProvidersMock.mockResolvedValue({
      data: [
        { alias: "stripe", displayName: "Stripe", isEnabled: true },
        { alias: "paypal", displayName: "PayPal", isEnabled: false },
      ],
    });

    const allEl = new MerchelloAutomatePaymentProviderPickerElement();
    document.body.appendChild(allEl);
    await vi.waitFor(() => {
      expect(allEl.shadowRoot?.querySelector("uui-select")).not.toBeNull();
    });

    const allSelect = allEl.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(allSelect?.options?.map((o) => o.value)).toEqual(["", "stripe", "paypal"]);
  });

  it("FulfilmentProviderPicker and ExchangeRateProviderPicker load providers cleanly", async () => {
    getFulfilmentProviderConfigurationsMock.mockResolvedValue({
      data: [{ key: "shipbob", displayName: "ShipBob", isEnabled: true }],
    });
    getAvailableFulfilmentProvidersMock.mockResolvedValue({
      data: [{ key: "supplier-direct", displayName: "Supplier Direct", isEnabled: false }],
    });

    const fulfEl = new MerchelloAutomateFulfilmentProviderPickerElement();
    document.body.appendChild(fulfEl);
    await vi.waitFor(() => {
      expect(fulfEl.shadowRoot?.querySelector("uui-select")).not.toBeNull();
    });
    const fulfSelect = fulfEl.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(fulfSelect?.options?.map((o) => o.value)).toEqual(["", "shipbob", "supplier-direct"]);

    getExchangeRateProvidersMock.mockResolvedValue({
      data: [{ alias: "frankfurter", displayName: "Frankfurter (ECB)", isActive: true }],
    });
    const fxEl = new MerchelloAutomateExchangeRateProviderPickerElement();
    document.body.appendChild(fxEl);
    await vi.waitFor(() => expect(getExchangeRateProvidersMock).toHaveBeenCalledTimes(1));
    await fxEl.updateComplete;
    const fxSelect = fxEl.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(fxSelect?.options?.map((o) => o.value)).toEqual(["", "frankfurter"]);
    expect(fxSelect?.options?.[1].name).toContain("[Active]");
  });

  it("CustomerTagPicker lets users pick an existing tag or switch to entering a custom tag", async () => {
    getAllCustomerTagsMock.mockResolvedValue({ data: ["vip", "wholesale"] });

    const el = new MerchelloAutomateCustomerTagPickerElement();
    el.config = createConfig({ allowCustom: true, allowEmpty: false });
    document.body.appendChild(el);
    await vi.waitFor(() => expect(getAllCustomerTagsMock).toHaveBeenCalledTimes(1));
    await el.updateComplete;

    const select = el.shadowRoot?.querySelector("uui-select") as SelectElementWithOptions | null;
    expect(select?.options?.map((o) => o.value)).toEqual(["", "vip", "wholesale"]);

    const newTagButton = el.shadowRoot?.querySelector("uui-button") as HTMLElement | null;
    expect(newTagButton).not.toBeNull();
    newTagButton!.click();
    await el.updateComplete;

    const input = el.shadowRoot?.querySelector("uui-input") as HTMLInputElement | null;
    expect(input).not.toBeNull();
    input!.value = "gold-tier";
    input!.dispatchEvent(new Event("input"));
    expect(el.value).toBe("gold-tier");
  });

  it("Entity modal pickers resolve saved IDs into human-readable cards and handle not-found IDs safely", async () => {
    getOrderMock.mockResolvedValue({
      data: {
        id: "inv-1",
        invoiceNumber: "INV-2026-001",
        total: 150,
        currencyCode: "GBP",
        currencySymbol: "£",
        paymentStatusDisplay: "Paid",
        billingAddress: { name: "Ada Lovelace", email: "ada@example.com" },
      },
    });
    const invEl = new MerchelloAutomateInvoicePickerElement();
    invEl.value = "inv-1";
    document.body.appendChild(invEl);
    await vi.waitFor(() => {
      expect(invEl.shadowRoot?.querySelector(".entity-card__title")?.textContent).toBe("INV-2026-001");
    });
    expect(invEl.shadowRoot?.querySelector(".entity-card__subtitle")?.textContent).toContain("Ada Lovelace");

    getFulfillmentOrderMock.mockResolvedValue({
      data: {
        id: "ord-1",
        invoiceId: "inv-1",
        invoiceNumber: "INV-2026-001",
        customerName: "Ada Lovelace",
        warehouseName: "London Hub",
        statusLabel: "Ready To Fulfill",
        customOrderStatusName: "Awaiting Engraving",
      },
    });
    const ordEl = new MerchelloAutomateOrderPickerElement();
    ordEl.value = "ord-1";
    document.body.appendChild(ordEl);
    await vi.waitFor(() => {
      expect(ordEl.shadowRoot?.querySelector(".entity-card__title")?.textContent).toBe("INV-2026-001");
    });
    expect(ordEl.shadowRoot?.querySelector(".entity-card__subtitle")?.textContent).toContain("Awaiting Engraving");

    getShipmentMock.mockResolvedValue({
      data: {
        id: "ship-1",
        orderId: "ord-1",
        invoiceNumber: "INV-2026-001",
        carrier: "FedEx",
        trackingNumber: "FX-999",
        statusLabel: "Shipped",
      },
    });
    const shipEl = new MerchelloAutomateShipmentPickerElement();
    shipEl.value = "ship-1";
    document.body.appendChild(shipEl);
    await vi.waitFor(() => {
      expect(shipEl.shadowRoot?.querySelector(".entity-card__title")?.textContent).toBe("FX-999");
    });
    expect(shipEl.shadowRoot?.querySelector(".entity-card__subtitle")?.textContent).toContain("FedEx");

    getPaymentMock.mockResolvedValue({ error: new Error("Not found") });
    const payEl = new MerchelloAutomatePaymentPickerElement();
    payEl.value = "missing-pay-id";
    document.body.appendChild(payEl);
    await vi.waitFor(() => {
      expect(payEl.shadowRoot?.querySelector(".entity-card--warning")).not.toBeNull();
    });
    expect(payEl.value).toBe("missing-pay-id");

    // Verify dynamic binding expressions are preserved without issuing API lookups
    const discEl = new MerchelloAutomateDiscountPickerElement();
    discEl.value = "${trigger.discountId}";
    document.body.appendChild(discEl);
    await discEl.updateComplete;
    expect(getDiscountMock).not.toHaveBeenCalled();
    expect(discEl.shadowRoot?.querySelector(".entity-card__title")?.textContent).toBe("${trigger.discountId}");

    // Smoke-check remaining entity picker elements instantiate cleanly
    expect(new MerchelloAutomateDraftOrderPickerElement()).toBeInstanceOf(HTMLElement);
    expect(new MerchelloAutomateSubscriptionPickerElement()).toBeInstanceOf(HTMLElement);
    expect(new MerchelloAutomateCustomerPickerElement()).toBeInstanceOf(HTMLElement);
    expect(new MerchelloAutomateSupplierPickerElement()).toBeInstanceOf(HTMLElement);
    expect(new MerchelloAutomateProductRootPickerElement()).toBeInstanceOf(HTMLElement);
  });
});
