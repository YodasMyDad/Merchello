import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";

const getWarehousesListMock = vi.fn();
const getCustomerSegmentsMock = vi.fn();
const getProductFeedsMock = vi.fn();
const getServerSideActionsMock = vi.fn();
const getAccessibleStoresMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/lit-element", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return { UmbLitElement: LitElement };
});

vi.mock("@umbraco-cms/backoffice/validation", () => ({
  UmbFormControlMixin: <TBase extends CustomElementConstructor>(Base: TBase) =>
    class extends Base {
      value: string | undefined = undefined;
    },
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
  },
}));

import { MerchelloAutomateWarehousePickerElement } from "@automate/components/warehouse-picker-property-editor.element.js";
import { MerchelloAutomateCustomerSegmentPickerElement } from "@automate/components/customer-segment-picker-property-editor.element.js";
import { MerchelloAutomateProductFeedPickerElement } from "@automate/components/product-feed-picker-property-editor.element.js";
import { MerchelloAutomateServerSideActionPickerElement } from "@automate/components/server-side-action-picker-property-editor.element.js";
import { MerchelloAutomateStorePickerElement } from "@automate/components/store-picker-property-editor.element.js";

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
});
