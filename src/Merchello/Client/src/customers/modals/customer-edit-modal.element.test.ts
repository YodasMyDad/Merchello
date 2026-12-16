import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getCustomerAddressesMock = vi.fn();
const getSubscriptionsMock = vi.fn();
const getGiftCardsMock = vi.fn();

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
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getCustomerAddresses: (...args: unknown[]) => getCustomerAddressesMock(...args),
    getSubscriptions: (...args: unknown[]) => getSubscriptionsMock(...args),
    getGiftCards: (...args: unknown[]) => getGiftCardsMock(...args),
    getAllCustomerTags: vi.fn().mockResolvedValue({ data: [] }),
    getActions: vi.fn().mockResolvedValue({ data: [] }),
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

// jsdom does not implement ElementInternals form-control methods used by @umbraco-ui/uui elements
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

import { MerchelloCustomerEditModalElement } from "@customers/modals/customer-edit-modal.element.js";

describe("customer edit modal", () => {
  beforeEach(() => {
    getCustomerAddressesMock.mockReset();
    getSubscriptionsMock.mockReset();
    getGiftCardsMock.mockReset();
    getSubscriptionsMock.mockResolvedValue({ data: { items: [], totalItems: 0 } });
    getGiftCardsMock.mockResolvedValue({ data: { items: [], totalItems: 0 } });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("S13-02: resolves Billing / Shipping / Billing & shipping labels from addressType even when addressTypeLabel is absent", async () => {
    getCustomerAddressesMock.mockResolvedValue({
      data: [
        {
          id: "addr-1",
          customerId: "cust-1",
          label: null,
          addressType: 1,
          isDefault: false,
          name: "Alice Billing",
          company: null,
          addressOne: "1 Bill St",
          addressTwo: null,
          townCity: "London",
          countyState: null,
          regionCode: null,
          postalCode: "EC1A 1BB",
          country: "UK",
          countryCode: "GB",
          phone: null,
          dateCreated: "2026-01-01T00:00:00Z",
          dateUpdated: "2026-01-01T00:00:00Z",
        },
        {
          id: "addr-2",
          customerId: "cust-1",
          label: null,
          addressType: 2,
          isDefault: false,
          name: "Alice Shipping",
          company: null,
          addressOne: "2 Ship Rd",
          addressTwo: null,
          townCity: "London",
          countyState: null,
          regionCode: null,
          postalCode: "SW1A 1AA",
          country: "UK",
          countryCode: "GB",
          phone: null,
          dateCreated: "2026-01-01T00:00:00Z",
          dateUpdated: "2026-01-01T00:00:00Z",
        },
        {
          id: "addr-3",
          customerId: "cust-1",
          label: null,
          addressType: 3,
          isDefault: true,
          name: "Alice Both",
          company: null,
          addressOne: "3 Both Ave",
          addressTwo: null,
          townCity: "London",
          countyState: null,
          regionCode: null,
          postalCode: "W1A 1AA",
          country: "UK",
          countryCode: "GB",
          phone: null,
          dateCreated: "2026-01-01T00:00:00Z",
          dateUpdated: "2026-01-01T00:00:00Z",
        },
      ],
    });

    const el = new MerchelloCustomerEditModalElement();
    el.data = {
      customer: {
        id: "cust-1",
        email: "alice@example.com",
        firstName: "Alice",
        lastName: "Smith",
        phone: null,
        notes: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 1,
        tags: [],
        isFlagged: false,
        acceptsMarketing: false,
        hasAccountTerms: false,
        paymentTermsDays: null,
        creditLimit: null,
      },
    };

    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const headers = Array.from(el.shadowRoot?.querySelectorAll(".address-card-header strong") ?? []).map(
      (n) => n.textContent?.trim(),
    );
    expect(headers).toEqual(["Billing", "Shipping", "Billing & shipping"]);
  });

  it("renders marketing consent audit metadata when present and omits it for legacy rows", async () => {
    getCustomerAddressesMock.mockResolvedValue({ data: [] });

    const elWithAudit = new MerchelloCustomerEditModalElement();
    elWithAudit.data = {
      customer: {
        id: "cust-audit",
        email: "audit@example.com",
        firstName: "Audit",
        lastName: "User",
        phone: null,
        notes: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 1,
        tags: [],
        isFlagged: false,
        acceptsMarketing: true,
        acceptsMarketingUpdatedAtUtc: "2026-06-15T10:30:00Z",
        marketingConsentSource: "double_opt_in_confirmation",
        marketingOptInLevel: 20,
        hasAccountTerms: false,
        paymentTermsDays: null,
        creditLimit: null,
      },
    };

    document.body.appendChild(elWithAudit);
    await new Promise((r) => setTimeout(r, 0));
    await elWithAudit.updateComplete;

    const auditMeta = elWithAudit.shadowRoot?.querySelector(".marketing-audit-meta")?.textContent ?? "";
    expect(auditMeta).toContain("Confirmed opt-in");
    expect(auditMeta).toContain("double_opt_in_confirmation");

    const elLegacy = new MerchelloCustomerEditModalElement();
    elLegacy.data = {
      customer: {
        ...elWithAudit.data.customer!,
        id: "cust-legacy",
        acceptsMarketingUpdatedAtUtc: null,
        marketingConsentSource: null,
        marketingOptInLevel: 0,
      },
    };

    document.body.appendChild(elLegacy);
    await new Promise((r) => setTimeout(r, 0));
    await elLegacy.updateComplete;

    expect(elLegacy.shadowRoot?.querySelector(".marketing-audit-meta")).toBeNull();
  });
});
