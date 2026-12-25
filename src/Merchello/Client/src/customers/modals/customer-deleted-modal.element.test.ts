import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { CustomerDetailDto } from "@customers/types/customer.types.js";

const deleteCustomerMock = vi.fn();
const modalOpenMock = vi.fn();
const notificationPeekMock = vi.fn();
const navigateMock = vi.fn();
let activeCustomer: Partial<CustomerDetailDto> | undefined;

function provideContext(token: unknown, callback: (context: unknown) => void): void {
  const key = String(token);
  if (key.includes("UMB_MODAL_MANAGER_CONTEXT")) {
    callback({ open: (...args: unknown[]) => modalOpenMock(...args) });
  } else if (key.includes("UMB_NOTIFICATION_CONTEXT")) {
    callback({ peek: (...args: unknown[]) => notificationPeekMock(...args) });
  } else if (key.includes("UMB_WORKSPACE_CONTEXT")) {
    callback({ customer: "customer", isLoadingCustomer: "isLoading", customerLoadError: "loadError", reloadCustomer: vi.fn() });
  }
}

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (context: unknown) => void): void {
        provideContext(token, callback);
      }
      observe(source: unknown, callback: (value: unknown) => void): void {
        callback(source === "customer" ? activeCustomer : source === "isLoading" ? false : undefined);
      }
    },
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({ UMB_WORKSPACE_CONTEXT: Symbol("UMB_WORKSPACE_CONTEXT") }));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(token: unknown, callback: (context: unknown) => void): void {
        provideContext(token, callback);
      }
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT") }));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: new Proxy(
    {},
    {
      get: (_target, name) =>
        name === "deleteCustomer"
          ? (...args: unknown[]): unknown => deleteCustomerMock(...args)
          : (): Promise<{ data: unknown }> => Promise.resolve({ data: [] }),
    },
  ),
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ currencyCode: "GBP", currencySymbol: "£", defaultPaginationPageSize: 25 }),
  getCurrencyCode: () => "GBP",
}));

vi.mock("@shared/utils/navigation.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  navigateToCustomersList: () => navigateMock(),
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

HTMLElement.prototype.hidePopover ??= () => {};
HTMLElement.prototype.showPopover ??= () => {};
HTMLElement.prototype.attachInternals = function () {
  return {
    setFormValue: () => {},
    setValidity: () => {},
    checkValidity: () => true,
    reportValidity: () => true,
    states: new Set(),
    validity: { valid: true },
  } as unknown as ElementInternals;
};

import { MERCHELLO_CUSTOMER_DELETED_MODAL } from "@customers/modals/customer-deleted-modal.token.js";
import { MerchelloCustomerDeletedModalElement } from "@customers/modals/customer-deleted-modal.element.js";
import { MerchelloCustomerEditModalElement } from "@customers/modals/customer-edit-modal.element.js";
import { MerchelloCustomerDetailElement } from "@customers/components/customer-detail.element.js";
import { getCustomerDeleteWarnings } from "@customers/utils/customer-delete.utils.js";

const WARNINGS = ["An upload was waiting for confirmation, so it was deleted.", "<b>Not markup</b>"];

interface DeleteHandler {
  _handleDeleteCustomer(): Promise<void>;
}

const customer = {
  id: "cust-1", email: "jo@example.com", firstName: "Jo", lastName: "Bloggs", orderCount: 0, tags: [], segments: [], addresses: [],
  marketingConsentHistory: [], savedPaymentMethods: [], giftCards: [], subscriptions: [], abandonedCheckouts: [], emailDeliveries: [],
} as unknown as CustomerDetailDto;

function flush(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

/** The confirmation is accepted. The warnings stay open until the returned function is called. */
function openModals(isRejected = false): () => void {
  let close: () => void = () => {};
  modalOpenMock.mockImplementation((_host: unknown, token: unknown) => ({
    onSubmit: () =>
      token === MERCHELLO_CUSTOMER_DELETED_MODAL
        ? new Promise<void>((resolve, reject) => {
            close = () => (isRejected ? reject(new Error("closed")) : resolve());
          })
        : Promise.resolve(),
  }));
  return () => close();
}

function getOpenedWarnings(): unknown {
  const call = modalOpenMock.mock.calls.find((args) => args[1] === MERCHELLO_CUSTOMER_DELETED_MODAL);
  return (call?.[2] as { data?: { warnings?: unknown } } | undefined)?.data?.warnings;
}

describe("customer delete warnings", () => {
  beforeEach(() => {
    [deleteCustomerMock, modalOpenMock, notificationPeekMock, navigateMock].forEach((mock) => mock.mockReset());
    activeCustomer = customer;
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("reads warnings only from an answer that has them", () => {
    expect(getCustomerDeleteWarnings({ warnings: WARNINGS })).toEqual(WARNINGS);
    for (const data of [undefined, null, "", {}, { warnings: null }, { warnings: [] }]) {
      expect(getCustomerDeleteWarnings(data)).toEqual([]);
    }
  });

  it("shows every warning as text and closes", async () => {
    const element = new MerchelloCustomerDeletedModalElement();
    const submit = vi.fn();
    element.data = { warnings: WARNINGS };
    (element as unknown as { modalContext: unknown }).modalContext = { submit, reject: vi.fn() };
    document.body.appendChild(element);
    await element.updateComplete;

    const items = Array.from(element.shadowRoot!.querySelectorAll("li")).map((item) => item.textContent);
    expect(items).toEqual(WARNINGS);
    element.shadowRoot!.querySelector("uui-button")!.dispatchEvent(new MouseEvent("click"));
    expect(submit).toHaveBeenCalledOnce();
  });

  it.each([false, true])("keeps the customer page open until the warnings are closed (dismissed: %s)", async (isRejected) => {
    deleteCustomerMock.mockResolvedValue({ data: { warnings: WARNINGS } });
    const close = openModals(isRejected);
    const detail = new MerchelloCustomerDetailElement();
    document.body.appendChild(detail);
    await flush();

    const deleted = (detail as unknown as DeleteHandler)._handleDeleteCustomer();
    await flush();
    expect(getOpenedWarnings()).toEqual(WARNINGS);
    expect(navigateMock).not.toHaveBeenCalled();

    close();
    await deleted;
    expect(navigateMock).toHaveBeenCalledOnce();
  });

  it("goes back to the list at once when there are no warnings", async () => {
    deleteCustomerMock.mockResolvedValue({});
    openModals();
    const detail = new MerchelloCustomerDetailElement();
    document.body.appendChild(detail);
    await flush();

    await (detail as unknown as DeleteHandler)._handleDeleteCustomer();

    expect(getOpenedWarnings()).toBeUndefined();
    expect(notificationPeekMock).toHaveBeenCalledWith("positive", expect.anything());
    expect(navigateMock).toHaveBeenCalledOnce();
  });

  it.each([
    [{ data: { warnings: WARNINGS } }, WARNINGS],
    [{}, undefined],
  ])("the edit panel reports the delete once nothing is left to read (%o)", async (answer, expected) => {
    deleteCustomerMock.mockResolvedValue(answer);
    const close = openModals();
    const submit = vi.fn();
    const editor = new MerchelloCustomerEditModalElement();
    editor.data = { customer } as unknown as MerchelloCustomerEditModalElement["data"];
    (editor as unknown as { modalContext: unknown }).modalContext = { submit, reject: vi.fn() };
    document.body.appendChild(editor);
    await flush();

    const deleted = (editor as unknown as DeleteHandler)._handleDeleteCustomer();
    await flush();
    expect(getOpenedWarnings()).toEqual(expected);
    expect(submit).toHaveBeenCalledTimes(expected ? 0 : 1);

    close();
    await deleted;
    expect(submit).toHaveBeenCalledOnce();
    expect(editor.value).toEqual({ isDeleted: true });
  });
});
