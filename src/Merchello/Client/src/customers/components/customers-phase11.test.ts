import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MarketingOptInLevel, type CustomerDetailDto, type CustomerListItemDto } from "@customers/types/customer.types.js";
import type { CriteriaFieldMetadataDto, SegmentCriteriaOptionsDto } from "@customers/types/segment.types.js";

const getCustomersMock = vi.fn();
const getCustomerFilterOptionsMock = vi.fn();
const bulkUpdateCustomerTagsMock = vi.fn();
const bulkUpdateCustomerSegmentsMock = vi.fn();
const exportCustomersCsvMock = vi.fn();
const getCustomerOrdersByIdMock = vi.fn();
const updateCustomerMock = vi.fn();
const revokeCustomerPaymentMethodMock = vi.fn();
const getCriteriaFieldsMock = vi.fn();
const getSegmentCriteriaOptionsMock = vi.fn();
const previewSegmentCriteriaMock = vi.fn();
const getProductDetailMock = vi.fn();
const getConfiguredLanguagesMock = vi.fn();
const getLocalityCountriesMock = vi.fn();
const getAllCustomerTagsMock = vi.fn();
const triggerBlobDownloadMock = vi.fn();
const navigateToCustomerDetailMock = vi.fn();

const modalOpenMock = vi.fn();
const notificationPeekMock = vi.fn();
let activeCustomerDetail: CustomerDetailDto | undefined;
let reloadCustomerMock = vi.fn();
let updateCustomerContextMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        const key = String(token);
        if (key.includes("UMB_WORKSPACE_CONTEXT")) {
          callback({
            customer: { __kind: "customer" },
            isLoadingCustomer: { __kind: "isLoading" },
            customerLoadError: { __kind: "loadError" },
            reloadCustomer: (...args: unknown[]) => reloadCustomerMock(...args),
            updateCustomer: (...args: unknown[]) => updateCustomerContextMock(...args),
          });
        } else if (key.includes("UMB_MODAL_MANAGER_CONTEXT")) {
          callback({ open: (...args: unknown[]) => modalOpenMock(...args) });
        } else if (key.includes("UMB_NOTIFICATION_CONTEXT")) {
          callback({ peek: (...args: unknown[]) => notificationPeekMock(...args) });
        }
      }
      observe(source: { __kind?: string } | undefined, callback: (val: unknown) => void): void {
        if (source?.__kind === "customer") callback(activeCustomerDetail);
        if (source?.__kind === "isLoading") callback(false);
        if (source?.__kind === "loadError") callback(undefined);
      }
    },
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: Symbol("UMB_WORKSPACE_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  umbOpenModal: vi.fn(),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getCustomers: (...args: unknown[]) => getCustomersMock(...args),
    getCustomerFilterOptions: (...args: unknown[]) => getCustomerFilterOptionsMock(...args),
    bulkUpdateCustomerTags: (...args: unknown[]) => bulkUpdateCustomerTagsMock(...args),
    bulkUpdateCustomerSegments: (...args: unknown[]) => bulkUpdateCustomerSegmentsMock(...args),
    exportCustomersCsv: (...args: unknown[]) => exportCustomersCsvMock(...args),
    getCustomerOrdersById: (...args: unknown[]) => getCustomerOrdersByIdMock(...args),
    updateCustomer: (...args: unknown[]) => updateCustomerMock(...args),
    revokeCustomerPaymentMethod: (...args: unknown[]) => revokeCustomerPaymentMethodMock(...args),
    getCriteriaFields: (...args: unknown[]) => getCriteriaFieldsMock(...args),
    getSegmentCriteriaOptions: (...args: unknown[]) => getSegmentCriteriaOptionsMock(...args),
    previewSegmentCriteria: (...args: unknown[]) => previewSegmentCriteriaMock(...args),
    getProductDetail: (...args: unknown[]) => getProductDetailMock(...args),
    getConfiguredLanguages: (...args: unknown[]) => getConfiguredLanguagesMock(...args),
    getLocalityCountries: (...args: unknown[]) => getLocalityCountriesMock(...args),
    getLocalityRegions: vi.fn().mockResolvedValue({ data: [] }),
    getAllCustomerTags: (...args: unknown[]) => getAllCustomerTagsMock(...args),
    getActions: vi.fn().mockResolvedValue({ data: [] }),
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({
    currencyCode: "GBP",
    currencySymbol: "£",
    defaultPaginationPageSize: 25,
  }),
  getCurrencyCode: () => "GBP",
}));

vi.mock("@shared/utils/file-download.js", () => ({
  triggerBlobDownload: (...args: unknown[]) => triggerBlobDownloadMock(...args),
}));

vi.mock("@shared/utils/navigation.js", async () => {
  const actual = await vi.importActual<typeof import("@shared/utils/navigation.js")>("@shared/utils/navigation.js");
  return {
    ...actual,
    navigateToCustomerDetail: (...args: unknown[]) => navigateToCustomerDetailMock(...args),
  };
});

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn().mockResolvedValue({ permissions: [] }),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

if (typeof globalThis.SVGAElement === "undefined" && typeof SVGElement !== "undefined") {
  (globalThis as unknown as Record<string, unknown>).SVGAElement = SVGElement;
}

if (typeof globalThis.ResizeObserver === "undefined") {
  (globalThis as unknown as Record<string, unknown>).ResizeObserver = class {
    observe(): void {}
    unobserve(): void {}
    disconnect(): void {}
  };
}

if (typeof HTMLElement !== "undefined") {
  if (!HTMLElement.prototype.hidePopover) {
    HTMLElement.prototype.hidePopover = () => {};
  }
  if (!HTMLElement.prototype.showPopover) {
    HTMLElement.prototype.showPopover = () => {};
  }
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

import "@customers/components/customers-list.element.js";
import "@customers/components/customer-detail.element.js";
import "@customers/components/segment-criteria-builder.element.js";
import "@customers/components/segment-preview.element.js";
import type { MerchelloCustomersListElement } from "@customers/components/customers-list.element.js";
import type { MerchelloCustomerDetailElement } from "@customers/components/customer-detail.element.js";
import type { MerchelloSegmentCriteriaBuilderElement } from "@customers/components/segment-criteria-builder.element.js";
import type { MerchelloSegmentPreviewElement } from "@customers/components/segment-preview.element.js";

const SAMPLE_CUSTOMER: CustomerListItemDto = {
  id: "cust-1",
  email: "ada@example.com",
  firstName: "Ada",
  lastName: "Lovelace",
  phone: "+44 7700 900001",
  notes: "VIP buyer",
  taxExempt: true,
  taxExemptionNumber: "VAT-123",
  preferredCulture: "en-GB",
  memberKey: "mem-1",
  dateCreated: "2026-01-10T10:00:00Z",
  orderCount: 5,
  totalSpend: 1250.5,
  averageOrderValue: 250.1,
  currencyCode: "GBP",
  lastOrderDate: "2026-03-01T12:00:00Z",
  countryCode: "GB",
  country: "United Kingdom",
  townCity: "London",
  tags: ["VIP", "Wholesale", "EarlyAdopter", "Repeat"],
  isFlagged: true,
  acceptsMarketing: true,
  marketingOptInLevel: MarketingOptInLevel.ConfirmedOptIn,
  hasAccountTerms: true,
  paymentTermsDays: 30,
  creditLimit: 5000,
  isAnonymized: false,
};

const SAMPLE_DETAIL: CustomerDetailDto = {
  ...SAMPLE_CUSTOMER,
  dateUpdated: "2026-03-02T12:00:00Z",
  anonymizedBy: null,
  firstOrderDate: "2026-01-12T10:00:00Z",
  cancelledOrderCount: 1,
  totalStoreCreditBalance: 45,
  totalGiftCardBalance: 100,
  linkedMember: {
    memberKey: "mem-1",
    username: "ada",
    email: "ada@example.com",
    name: "Ada Lovelace",
    isApproved: true,
    isLockedOut: false,
    createDate: "2026-01-10T10:00:00Z",
    lastLoginDate: "2026-03-01T08:00:00Z",
  },
  outstandingBalance: {
    currencyCode: "GBP",
    totalOutstanding: 300,
    totalOverdue: 50,
    invoiceCount: 2,
    overdueCount: 1,
    nextDueDate: null,
    creditLimit: 5000,
    creditLimitExceeded: false,
    availableCredit: 4700,
    creditUtilizationPercent: 6,
    creditWarningLevel: "ok",
  },
  segments: [{ id: "seg-vip", name: "VIP Buyers", segmentType: "Automated" }],
  addresses: [],
  marketingConsentHistory: [
    {
      id: "evt-1",
      dateCreated: "2026-01-15T09:00:00Z",
      actionDescription: "Opted in via Checkout",
      previousAcceptsMarketing: false,
      newAcceptsMarketing: true,
      previousOptInLevel: "Unknown",
      newOptInLevel: "ConfirmedOptIn",
      consentSource: "Checkout",
      userName: "System",
    },
  ],
  savedPaymentMethods: [
    {
      id: "pm-1",
      providerAlias: "stripe",
      methodType: "Card",
      methodTypeLabel: "Card",
      cardBrand: "Visa",
      last4: "4242",
      expiryMonth: 12,
      expiryYear: 2029,
      displayLabel: "Visa ending in 4242",
      billingName: "Ada Lovelace",
      billingEmail: "ada@example.com",
      isDefault: true,
      isVerified: true,
      dateCreated: "2026-01-12T10:00:00Z",
      dateLastUsed: "2026-03-01T12:00:00Z",
    },
  ],
  giftCards: [
    {
      id: "gc-1",
      maskedCode: "XXXX-XXXX-1234",
      cardType: "StoreCredit",
      cardTypeLabel: "Store credit",
      initialBalance: 50,
      currentBalance: 45,
      currencyCode: "GBP",
      status: "Active",
      statusLabel: "Active",
      statusCssClass: "positive",
      isReloadable: true,
      expirationDate: null,
      dateCreated: "2026-02-01T10:00:00Z",
      relationship: "Owner",
    },
  ],
  subscriptions: [],
  abandonedCheckouts: [],
  emailDeliveries: [
    {
      id: "em-1",
      topic: "Order.Created",
      entityType: "Invoice",
      entityId: "inv-1",
      emailRecipients: "ada@example.com",
      emailSubject: "Order #1001 Confirmed",
      status: "Succeeded",
      statusLabel: "Sent",
      statusCssClass: "positive",
      errorMessage: null,
      attemptNumber: 1,
      dateCreated: "2026-03-01T12:01:00Z",
      dateSent: "2026-03-01T12:01:02Z",
      dateCompleted: "2026-03-01T12:01:03Z",
    },
  ],
};

const CRITERIA_FIELDS: CriteriaFieldMetadataDto[] = [
  {
    field: "OrderCount",
    label: "Order Count",
    description: "Total completed orders",
    valueType: "Number",
    supportedOperators: ["Equals", "GreaterThan"],
    category: "Orders",
  },
  {
    field: "CountryCode",
    label: "Country",
    description: "ISO country code",
    valueType: "String",
    supportedOperators: ["Equals", "NotEquals"],
    inputHint: "country",
    category: "Customer",
  },
  {
    field: "Country",
    label: "Country (Legacy Name)",
    description: "Legacy billing country name",
    valueType: "String",
    supportedOperators: ["Equals", "Contains"],
    category: "Customer",
    isDeprecated: true,
  },
  {
    field: "Tag",
    label: "Customer Tag",
    description: "Customer tag",
    valueType: "String",
    supportedOperators: ["Contains", "NotContains"],
    inputHint: "tag",
    category: "Customer",
  },
  {
    field: "AcceptsMarketing",
    label: "Accepts Marketing",
    description: "Marketing opt-in status",
    valueType: "Boolean",
    supportedOperators: ["Equals", "NotEquals"],
    inputHint: "boolean",
    category: "Engagement",
  },
  {
    field: "PurchasedProduct",
    label: "Purchased Product",
    description: "Purchased product",
    valueType: "String",
    supportedOperators: ["Contains", "NotContains"],
    inputHint: "product",
    category: "Purchases",
  },
];

const CRITERIA_OPTIONS: SegmentCriteriaOptionsDto = {
  countries: [{ value: "GB", label: "United Kingdom" }, { value: "US", label: "United States" }],
  tags: ["VIP", "Wholesale"],
  collections: [{ value: "col-1", label: "Summer Sale" }],
  cultures: [{ value: "en-GB", label: "English (United Kingdom)" }],
  currencies: ["GBP", "USD"],
  channels: ["Online Store", "POS"],
};

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  await new Promise((resolve) => setTimeout(resolve, 0));
}

describe("Phase 11 Customer Profile, List Upgrades & Segmentation UI", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    activeCustomerDetail = SAMPLE_DETAIL;
    vi.clearAllMocks();

    getCustomersMock.mockResolvedValue({
      data: { items: [SAMPLE_CUSTOMER], page: 1, pageSize: 25, totalItems: 1, totalPages: 1 },
    });
    getCustomerFilterOptionsMock.mockResolvedValue({
      data: {
        tags: ["VIP", "Wholesale"],
        countries: [{ value: "GB", label: "United Kingdom (GB)" }],
        segments: [
          { id: "seg-manual", name: "Manual VIPs", segmentType: "Manual" },
          { id: "seg-auto", name: "High Spenders", segmentType: "Automated" },
        ],
      },
    });
    bulkUpdateCustomerTagsMock.mockResolvedValue({
      data: { totalRequested: 1, succeededCount: 1, skippedCount: 0, failedCount: 0, errors: [] },
    });
    bulkUpdateCustomerSegmentsMock.mockResolvedValue({
      data: { totalRequested: 1, succeededCount: 1, skippedCount: 0, failedCount: 0, errors: [] },
    });
    exportCustomersCsvMock.mockResolvedValue({
      blob: new Blob(["Email\nada@example.com\n"], { type: "text/csv" }),
      filename: "customers.csv",
    });
    getCustomerOrdersByIdMock.mockResolvedValue({
      data: { items: [], page: 1, pageSize: 10, totalItems: 0, totalPages: 0 },
    });
    updateCustomerMock.mockResolvedValue({ data: SAMPLE_CUSTOMER });
    revokeCustomerPaymentMethodMock.mockResolvedValue({});
    getCriteriaFieldsMock.mockResolvedValue({ data: CRITERIA_FIELDS });
    getSegmentCriteriaOptionsMock.mockResolvedValue({ data: CRITERIA_OPTIONS });
    previewSegmentCriteriaMock.mockResolvedValue({
      data: {
        items: [{ id: "cust-1", name: "Ada Lovelace", email: "ada@example.com", orderCount: 5, totalSpend: 1250.5 }],
        statistics: { totalMembers: 1, activeMembers: 1, totalRevenue: 1250.5, averageOrderValue: 250.1 },
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
        isValid: true,
        errors: [],
      },
    });
    getProductDetailMock.mockResolvedValue({ data: { id: "prod-1", rootName: "Ergonomic Chair" } });
    getConfiguredLanguagesMock.mockResolvedValue({ data: { languages: [] } });
    getLocalityCountriesMock.mockResolvedValue({ data: [{ code: "GB", name: "United Kingdom" }] });
    getAllCustomerTagsMock.mockResolvedValue({ data: ["VIP", "Wholesale"] });
  });

  afterEach(() => {
    document.body.innerHTML = "";
    vi.useRealTimers();
  });

  it("renders upgraded Customers List columns, supports sorting, filters, and bulk CSV export", async () => {
    const el = document.createElement("merchello-customers-list") as MerchelloCustomersListElement;
    document.body.appendChild(el);
    await flushMicrotasks();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Ada Lovelace");
    expect(text).toContain("London, GB");
    expect(text).toContain("Net 30");
    expect(text).toContain("Tax exempt");
    expect(text).toContain("+1"); // 4 tags -> 3 shown + +1 overflow

    const profileLink = el.shadowRoot?.querySelector<HTMLAnchorElement>("a.customer-name-link");
    expect(profileLink?.getAttribute("href")).toBe(
      "section/merchello/workspace/merchello-customers/edit/customers/customer/cust-1",
    );

    // Click LTV sort button
    const sortButtons = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>("button.sort-button") ?? []);
    const ltvSortBtn = sortButtons.find((b) => b.textContent?.includes("Lifetime spend"));
    expect(ltvSortBtn).toBeTruthy();
    ltvSortBtn?.click();
    await flushMicrotasks();
    expect(getCustomersMock).toHaveBeenLastCalledWith(
      expect.objectContaining({ sortBy: "totalSpend", sortDir: "desc" }),
    );

    // Export filtered CSV
    const exportBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Export CSV"),
    );
    exportBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await flushMicrotasks();
    expect(exportCustomersCsvMock).toHaveBeenCalledOnce();
    expect(triggerBlobDownloadMock).toHaveBeenCalledOnce();

    // Open Filters panel and verify country label does not duplicate ISO suffix
    const filtersBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Filters"),
    );
    filtersBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await el.updateComplete;
    const countrySelect = Array.from(el.shadowRoot?.querySelectorAll("uui-select") ?? []).find(
      (s) => s.getAttribute("label") === "Country",
    ) as unknown as { options: Array<{ name: string; value: string }> } | undefined;
    expect(countrySelect?.options.find((o) => o.value === "GB")?.name).toBe("United Kingdom (GB)");

    // Select customer row, open Bulk tag panel, type uncommitted tag without pressing Enter, and click Apply tags
    const rowCheckbox = el.shadowRoot?.querySelectorAll("uui-checkbox")[1] as (HTMLElement & { checked: boolean }) | undefined;
    expect(rowCheckbox).toBeTruthy();
    if (rowCheckbox) {
      rowCheckbox.checked = true;
      rowCheckbox.dispatchEvent(new Event("change", { bubbles: true }));
    }
    await el.updateComplete;

    const bulkTagBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Bulk tag"),
    );
    bulkTagBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await el.updateComplete;

    const addTagComponent = el.shadowRoot?.querySelector("merchello-tag-input[data-bulk-tags='add']");
    const innerInput = addTagComponent?.shadowRoot?.querySelector<HTMLInputElement>("input#tag-input");
    expect(innerInput).toBeTruthy();
    if (innerInput) {
      innerInput.value = "GoldTier";
      innerInput.dispatchEvent(new Event("input", { bubbles: true }));
    }

    const applyTagsBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Apply tags"),
    );
    applyTagsBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await flushMicrotasks();
    expect(bulkUpdateCustomerTagsMock).toHaveBeenCalledWith({
      customerIds: ["cust-1"],
      addTags: ["GoldTier"],
      removeTags: [],
    });
  });

  it("renders unified Customer Detail workspace with KPIs, commerce entities, and preserves PendingConfirmation on save", async () => {
    activeCustomerDetail = {
      ...SAMPLE_DETAIL,
      acceptsMarketing: false,
      marketingOptInLevel: MarketingOptInLevel.PendingConfirmation,
    };

    const el = document.createElement("merchello-customer-detail") as MerchelloCustomerDetailElement;
    document.body.appendChild(el);
    await flushMicrotasks();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Ada Lovelace");
    expect(text).toContain("VIP Buyers");
    const boxHeadlines = Array.from(el.shadowRoot?.querySelectorAll("uui-box") ?? []).map(
      (b) => b.getAttribute("headline") ?? "",
    );
    expect(boxHeadlines.some((h) => h.startsWith("Orders ("))).toBe(true);

    // Update notes so form becomes dirty, without toggling marketing opt-in
    const notesTextarea = el.shadowRoot?.querySelector<HTMLTextAreaElement>("uui-textarea");
    expect(notesTextarea).toBeTruthy();
    if (notesTextarea) {
      notesTextarea.value = "Updated VIP note";
      notesTextarea.dispatchEvent(new Event("input", { bubbles: true }));
    }
    await el.updateComplete;

    // Trigger save without changing marketing opt-in toggle -> must NOT pass acceptsMarketing: false
    const saveBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Save changes"),
    );
    expect(saveBtn).toBeTruthy();
    saveBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await flushMicrotasks();

    expect(updateCustomerMock).toHaveBeenCalledWith(
      "cust-1",
      expect.objectContaining({ notes: "Updated VIP note" }),
    );
    expect(updateCustomerMock).toHaveBeenCalledWith(
      "cust-1",
      expect.not.objectContaining({ acceptsMarketing: false }),
    );
  });

  it("hides deprecated legacy Country field for new rules, retains it for legacy rules, and resolves PurchasedProduct names", async () => {
    const el = document.createElement("merchello-segment-criteria-builder") as MerchelloSegmentCriteriaBuilderElement;
    el.criteria = [
      { field: "Country", operator: "Equals", value: "United Kingdom" },
      { field: "PurchasedProduct", operator: "Contains", value: "prod-1" },
    ];
    document.body.appendChild(el);
    await flushMicrotasks();
    await el.updateComplete;

    // Product detail name is resolved instead of displaying raw GUID
    expect(getProductDetailMock).toHaveBeenCalledWith("prod-1");
    expect(el.shadowRoot?.textContent).toContain("Ergonomic Chair");
    expect(el.shadowRoot?.textContent).not.toContain("prod-1");

    // Field dropdown for row 0 keeps legacy Country; row 1 hides deprecated Country
    const rows = Array.from(el.shadowRoot?.querySelectorAll(".criterion-row") ?? []);
    expect(rows).toHaveLength(2);
    const row0FieldSelect = rows[0].querySelector("uui-select") as unknown as { options: Array<{ value: string }> };
    const row1FieldSelect = rows[1].querySelector("uui-select") as unknown as { options: Array<{ value: string }> };
    expect(row0FieldSelect.options.some((o) => o.value === "Country")).toBe(true);
    expect(row1FieldSelect.options.some((o) => o.value === "Country")).toBe(false);
    expect(row1FieldSelect.options.some((o) => o.value === "CountryCode")).toBe(true);
  });

  it("runs live pre-save preview with clickable customer rows and displays validation hints cleanly", async () => {
    const el = document.createElement("merchello-segment-preview") as MerchelloSegmentPreviewElement;
    el.liveMode = true;
    el.matchMode = "All";
    el.criteria = [{ field: "AcceptsMarketing", operator: "Equals", value: true }];
    document.body.appendChild(el);
    await flushMicrotasks();
    await el.updateComplete;

    expect(previewSegmentCriteriaMock).toHaveBeenCalledWith(
      expect.objectContaining({
        criteria: [{ field: "AcceptsMarketing", operator: "Equals", value: true }],
        matchMode: "All",
      }),
    );

    const link = el.shadowRoot?.querySelector<HTMLAnchorElement>("a.customer-link");
    expect(link?.textContent?.trim()).toBe("Ada Lovelace");
    expect(link?.getAttribute("href")).toBe(
      "section/merchello/workspace/merchello-customers/edit/customers/customer/cust-1",
    );

    // Invalid criteria preview displays friendly validation notice
    previewSegmentCriteriaMock.mockResolvedValueOnce({
      data: {
        items: [],
        statistics: { totalMembers: 0, activeMembers: 0, totalRevenue: 0, averageOrderValue: 0 },
        page: 1,
        pageSize: 25,
        totalItems: 0,
        totalPages: 0,
        isValid: false,
        errors: ["Country code is required."],
      },
    });
    el.criteria = [{ field: "CountryCode", operator: "Equals", value: "" }];
    await new Promise((resolve) => setTimeout(resolve, 400));
    await flushMicrotasks();
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("Country code is required.");
  });
});
