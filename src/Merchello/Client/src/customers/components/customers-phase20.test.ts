import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type {
  AccountActivationInviteResultDto,
  AccountActivationSummaryDto,
  CustomerDetailDto,
} from "@customers/types/customer.types.js";

const getAccountActivationSummaryMock = vi.fn();
const sendAccountActivationInvitesMock = vi.fn();
const sendCustomerAccountActivationInviteMock = vi.fn();
const createStarterEmailsMock = vi.fn();
const getCustomersMock = vi.fn();
const getCustomerFilterOptionsMock = vi.fn();
const getCustomerOrdersByIdMock = vi.fn();
const getAllCustomerTagsMock = vi.fn();
const getConfiguredLanguagesMock = vi.fn();

const modalOpenMock = vi.fn();
const notificationPeekMock = vi.fn();
let activeCustomerDetail: CustomerDetailDto | undefined;
let reloadCustomerMock = vi.fn();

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

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  class MockUmbModalBaseElement<TData = unknown, TValue = unknown> extends LitElement {
    data?: TData;
    value?: TValue;
    modalContext?: { submit: () => void; reject: () => void };
    consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
      const key = String(token);
      if (key.includes("UMB_NOTIFICATION_CONTEXT")) {
        callback({ peek: (...args: unknown[]) => notificationPeekMock(...args) });
      } else if (key.includes("UMB_MODAL_MANAGER_CONTEXT")) {
        callback({ open: (...args: unknown[]) => modalOpenMock(...args) });
      }
    }
  }
  return {
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UmbModalBaseElement: MockUmbModalBaseElement,
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getAccountActivationSummary: (...args: unknown[]) => getAccountActivationSummaryMock(...args),
    sendAccountActivationInvites: (...args: unknown[]) => sendAccountActivationInvitesMock(...args),
    sendCustomerAccountActivationInvite: (...args: unknown[]) => sendCustomerAccountActivationInviteMock(...args),
    createStarterEmails: (...args: unknown[]) => createStarterEmailsMock(...args),
    getCustomers: (...args: unknown[]) => getCustomersMock(...args),
    getCustomerFilterOptions: (...args: unknown[]) => getCustomerFilterOptionsMock(...args),
    getCustomerOrdersById: (...args: unknown[]) => getCustomerOrdersByIdMock(...args),
    getAllCustomerTags: (...args: unknown[]) => getAllCustomerTagsMock(...args),
    getConfiguredLanguages: (...args: unknown[]) => getConfiguredLanguagesMock(...args),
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

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
    hasAny(): boolean {
      return true;
    }
  },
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

import "@customers/modals/account-activation-modal.element.js";
import "@customers/components/customers-list.element.js";
import "@customers/components/customer-detail.element.js";
import type { MerchelloAccountActivationModalElement } from "@customers/modals/account-activation-modal.element.js";
import type { MerchelloCustomersListElement } from "@customers/components/customers-list.element.js";
import type { MerchelloCustomerDetailElement } from "@customers/components/customer-detail.element.js";

function flushMicrotasks(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

function makeSummary(overrides: Partial<AccountActivationSummaryDto> = {}): AccountActivationSummaryDto {
  return {
    unlinkedEligibleCount: 14,
    invitedPendingCount: 2,
    linkedMemberCount: 8,
    hasEnabledEmailTemplate: true,
    hasStoreWebsiteUrl: true,
    ...overrides,
  };
}

function makeInviteResult(overrides: Partial<AccountActivationInviteResultDto> = {}): AccountActivationInviteResultDto {
  return {
    totalRequested: 14,
    eligibleCount: 12,
    sentCount: 12,
    skippedAlreadyLinkedCount: 0,
    skippedAlreadyInvitedCount: 2,
    skippedInvalidEmailCount: 0,
    skippedOutOfScopeCount: 0,
    failedCount: 0,
    hasMoreEligible: false,
    hasEnabledEmailTemplate: true,
    emailTemplateWarning: null,
    errors: [],
    ...overrides,
  };
}

function makeCustomerDetail(overrides: Partial<CustomerDetailDto> = {}): CustomerDetailDto {
  return {
    id: "cust-migrated-1",
    email: "migrated.shopper@example.com",
    firstName: "Maya",
    lastName: "Lin",
    phone: null,
    notes: null,
    taxExempt: false,
    taxExemptionNumber: null,
    memberKey: null,
    dateCreated: "2025-01-01T00:00:00Z",
    dateUpdated: "2025-01-01T00:00:00Z",
    orderCount: 3,
    totalSpend: 199.5,
    currencyCode: "GBP",
    tags: [],
    isFlagged: false,
    acceptsMarketing: false,
    hasAccountTerms: false,
    paymentTermsDays: null,
    creditLimit: null,
    isAnonymized: false,
    anonymizedBy: null,
    firstOrderDate: "2024-06-01T00:00:00Z",
    cancelledOrderCount: 0,
    totalStoreCreditBalance: 0,
    totalGiftCardBalance: 0,
    linkedMember: null,
    outstandingBalance: null,
    segments: [],
    addresses: [],
    marketingConsentHistory: [],
    savedPaymentMethods: [],
    giftCards: [],
    subscriptions: [],
    abandonedCheckouts: [],
    emailDeliveries: [],
    accountActivationInviteSentAtUtc: null,
    accountActivatedAtUtc: null,
    ...overrides,
  };
}

describe("Phase 20 Backoffice Customer Account Activation UI", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    activeCustomerDetail = undefined;
    reloadCustomerMock = vi.fn().mockResolvedValue(undefined);
    getCustomerFilterOptionsMock.mockResolvedValue({ data: { tags: [], countries: [], segments: [] } });
    getCustomersMock.mockResolvedValue({
      data: { items: [], page: 1, pageSize: 25, totalItems: 0, totalPages: 0 },
    });
    getCustomerOrdersByIdMock.mockResolvedValue({
      data: { items: [], page: 1, pageSize: 10, totalItems: 0, totalPages: 0 },
    });
    getAllCustomerTagsMock.mockResolvedValue({ data: [] });
    getConfiguredLanguagesMock.mockResolvedValue({ data: { isMultiLanguage: false, languages: [] } });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("account-activation-modal shows 1-click starter email button when template is disabled and sends bulk wave", async () => {
    getAccountActivationSummaryMock
      .mockResolvedValueOnce({ data: makeSummary({ hasEnabledEmailTemplate: false }) })
      .mockResolvedValue({ data: makeSummary({ hasEnabledEmailTemplate: true }) });
    createStarterEmailsMock.mockResolvedValue({
      data: { createdCount: 1, message: "Enabled Customer Account Activation starter email." },
    });
    sendAccountActivationInvitesMock.mockResolvedValue({
      data: makeInviteResult({ sentCount: 12, hasMoreEligible: true }),
    });

    const modal = document.createElement("merchello-account-activation-modal") as MerchelloAccountActivationModalElement;
    modal.data = { mode: "bulk", segments: [{ id: "seg-1", name: "Shopify Imported", segmentType: "Manual" }] };
    modal.modalContext = { submit: vi.fn(), reject: vi.fn() } as unknown as MerchelloAccountActivationModalElement["modalContext"];
    document.body.appendChild(modal);
    await flushMicrotasks();
    await modal.updateComplete;

    // Missing email warning, disabled Send button, and 1-click enable button render
    expect(modal.shadowRoot?.textContent).toContain("Activation email template is not enabled");
    const disabledSendBtn = modal.shadowRoot?.querySelector('uui-button[type="submit"][form="account-activation-form"]');
    expect(disabledSendBtn?.hasAttribute("disabled")).toBe(true);

    const enableBtn = Array.from(modal.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Enable starter email template"),
    );
    expect(enableBtn).toBeDefined();
    enableBtn!.click();
    await flushMicrotasks();
    await modal.updateComplete;

    expect(createStarterEmailsMock).toHaveBeenCalledWith({
      topics: ["customer.account_activation"],
      enableByDefault: true,
    });

    // After template is enabled, Send button is enabled and bulk submission requires confirmation modal
    const sendBtn = modal.shadowRoot?.querySelector('uui-button[type="submit"][form="account-activation-form"]');
    expect(sendBtn).not.toBeNull();
    expect(sendBtn?.hasAttribute("disabled")).toBe(false);

    modalOpenMock.mockReturnValueOnce({ onSubmit: () => Promise.resolve(undefined) });
    modal.shadowRoot?.querySelector("form#account-activation-form")?.dispatchEvent(
      new Event("submit", { cancelable: true }),
    );
    await flushMicrotasks();
    await modal.updateComplete;

    expect(modalOpenMock).toHaveBeenCalled();
    expect(sendAccountActivationInvitesMock).toHaveBeenCalledWith({
      segmentId: null,
      onlyUninvited: true,
      expiryDays: 7,
    });
    expect(modal.shadowRoot?.querySelector("uui-box[headline='Invitation batch summary']")).not.toBeNull();
    expect(modal.shadowRoot?.textContent).toContain("12");
    expect(modal.shadowRoot?.textContent).toContain("Send next wave");
  });

  it("customers-list passes hasMemberAccount filter and opens activation modal from header button", async () => {
    const list = document.createElement("merchello-customers-list") as MerchelloCustomersListElement;
    document.body.appendChild(list);
    await flushMicrotasks();
    await list.updateComplete;
    await flushMicrotasks();
    await list.updateComplete;

    // Open filter panel and select "No account" (hasMemberAccount = false)
    const filtersBtn = Array.from(list.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.getAttribute("label") === "Filters" || b.textContent?.includes("Filters"),
    );
    expect(filtersBtn).toBeDefined();
    filtersBtn!.click();
    await list.updateComplete;
    await flushMicrotasks();
    await list.updateComplete;

    const accountSelect = list.shadowRoot?.querySelector<HTMLSelectElement>("#cl-filter-account");
    expect(accountSelect).not.toBeNull();
    accountSelect!.value = "false";
    accountSelect!.dispatchEvent(new Event("change", { bubbles: true }));
    await flushMicrotasks();

    expect(getCustomersMock).toHaveBeenLastCalledWith(
      expect.objectContaining({ hasMemberAccount: false }),
    );

    // Click top-bar Send activation invites button -> opens MERCHELLO_ACCOUNT_ACTIVATION_MODAL in bulk mode
    modalOpenMock.mockReturnValue({ onSubmit: () => Promise.resolve({ sentCount: 0 }) });
    const inviteBtn = Array.from(list.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Send activation invites"),
    );
    expect(inviteBtn).toBeDefined();
    inviteBtn!.click();
    await flushMicrotasks();

    expect(modalOpenMock).toHaveBeenCalledWith(
      list,
      expect.objectContaining({ alias: "Merchello.Customer.AccountActivation.Modal" }),
      expect.objectContaining({ data: expect.objectContaining({ mode: "bulk" }) }),
    );
  });

  it("customer-detail shows Send activation invite for unlinked real email and hides it for placeholder email", async () => {
    activeCustomerDetail = makeCustomerDetail();
    sendCustomerAccountActivationInviteMock.mockResolvedValue({ data: makeInviteResult({ sentCount: 1 }) });

    const detail = document.createElement("merchello-customer-detail") as MerchelloCustomerDetailElement;
    document.body.appendChild(detail);
    await flushMicrotasks();
    await detail.updateComplete;

    const sendBtn = Array.from(detail.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Send activation invite"),
    );
    expect(sendBtn).toBeDefined();
    sendBtn!.click();
    await flushMicrotasks();

    expect(sendCustomerAccountActivationInviteMock).toHaveBeenCalledWith("cust-migrated-1");
    expect(reloadCustomerMock).toHaveBeenCalled();

    // Synthesized placeholder email hides the activation invite button
    document.body.innerHTML = "";
    activeCustomerDetail = makeCustomerDetail({ id: "cust-placeholder", email: "no-email-42@imported.local" });
    const placeholderDetail = document.createElement("merchello-customer-detail") as MerchelloCustomerDetailElement;
    document.body.appendChild(placeholderDetail);
    await flushMicrotasks();
    await placeholderDetail.updateComplete;

    const hiddenBtn = Array.from(placeholderDetail.shadowRoot?.querySelectorAll("uui-button") ?? []).find((b) =>
      b.textContent?.includes("Send activation invite"),
    );
    expect(hiddenBtn).toBeUndefined();
  });
});
