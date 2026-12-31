import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getCustomerAddressesMock = vi.fn();
const createCustomerAddressMock = vi.fn();
const updateCustomerAddressMock = vi.fn();
const deleteCustomerAddressMock = vi.fn();
const updateCustomerMock = vi.fn();
const resendMarketingConfirmationMock = vi.fn();
const getConfiguredLanguagesMock = vi.fn();
const getLocalityCountriesMock = vi.fn();
const getLocalityRegionsMock = vi.fn();
const getSubscriptionsMock = vi.fn();
const getGiftCardsMock = vi.fn();
const getAllCustomerTagsMock = vi.fn();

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
    createCustomerAddress: (...args: unknown[]) => createCustomerAddressMock(...args),
    updateCustomerAddress: (...args: unknown[]) => updateCustomerAddressMock(...args),
    deleteCustomerAddress: (...args: unknown[]) => deleteCustomerAddressMock(...args),
    updateCustomer: (...args: unknown[]) => updateCustomerMock(...args),
    resendMarketingConfirmation: (...args: unknown[]) => resendMarketingConfirmationMock(...args),
    getConfiguredLanguages: (...args: unknown[]) => getConfiguredLanguagesMock(...args),
    getLocalityCountries: (...args: unknown[]) => getLocalityCountriesMock(...args),
    getLocalityRegions: (...args: unknown[]) => getLocalityRegionsMock(...args),
    getSubscriptions: (...args: unknown[]) => getSubscriptionsMock(...args),
    getGiftCards: (...args: unknown[]) => getGiftCardsMock(...args),
    getAllCustomerTags: (...args: unknown[]) => getAllCustomerTagsMock(...args),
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

if (typeof globalThis.SVGAElement === "undefined" && typeof SVGElement !== "undefined") {
  (globalThis as unknown as Record<string, unknown>).SVGAElement = SVGElement;
}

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
    createCustomerAddressMock.mockReset();
    updateCustomerAddressMock.mockReset();
    deleteCustomerAddressMock.mockReset();
    updateCustomerMock.mockReset();
    resendMarketingConfirmationMock.mockReset();
    getConfiguredLanguagesMock.mockReset();
    getLocalityCountriesMock.mockReset();
    getLocalityRegionsMock.mockReset();
    getSubscriptionsMock.mockReset();
    getGiftCardsMock.mockReset();
    getAllCustomerTagsMock.mockReset();
    getAllCustomerTagsMock.mockResolvedValue({ data: [] });
    getConfiguredLanguagesMock.mockResolvedValue({
      data: {
        languages: [
          { isoCode: "en-GB", cultureName: "English (United Kingdom)", isDefault: true, isMandatory: true },
          { isoCode: "fr-FR", cultureName: "French (France)", isDefault: false, isMandatory: false },
        ],
      },
    });
    getLocalityCountriesMock.mockResolvedValue({
      data: [
        { code: "GB", name: "United Kingdom" },
        { code: "US", name: "United States" },
      ],
    });
    getLocalityRegionsMock.mockResolvedValue({ data: [] });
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

  it("says that the tags could not be loaded, and loads them again on request", async () => {
    getCustomerAddressesMock.mockResolvedValue({ data: [] });
    getAllCustomerTagsMock.mockResolvedValueOnce({ error: new Error("Server down") });
    const el = new MerchelloCustomerEditModalElement();
    el.data = { customer: { id: "cust-1", email: "a@example.com", tags: ["vip"], dateCreated: "2026-01-01T00:00:00Z" } } as never;
    document.body.appendChild(el);

    const findError = (): Element | null | undefined => el.shadowRoot?.querySelector("merchello-load-error");
    await vi.waitFor(() => expect(findError()).toBeTruthy());
    expect((findError() as unknown as { message: string }).message).toBe("Server down");

    findError()?.dispatchEvent(new CustomEvent("retry"));
    await vi.waitFor(() => expect(findError()).toBeNull());
    expect(getAllCustomerTagsMock).toHaveBeenCalledTimes(2);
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
    expect(auditMeta).toContain("Double opt-in confirmation");
    expect(auditMeta).not.toContain("double_opt_in_confirmation");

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

  it("Phase 3 (P1-08): renders configured languages in uui-select and sends clearPreferredCulture when reset to store default", async () => {
    getCustomerAddressesMock.mockResolvedValue({ data: [] });
    updateCustomerMock.mockResolvedValue({
      data: { id: "cust-culture", email: "culture@example.com", preferredCulture: null },
    });

    const el = new MerchelloCustomerEditModalElement();
    el.modalContext = { submit: vi.fn(), reject: vi.fn() } as unknown as typeof el.modalContext;
    el.data = {
      customer: {
        id: "cust-culture",
        email: "culture@example.com",
        firstName: "Marie",
        lastName: "Curie",
        phone: null,
        notes: null,
        preferredCulture: "fr-FR",
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 0,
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

    // Must render <uui-select>, NOT <uui-input> fallback!
    const cultureSelect = el.shadowRoot?.querySelector<
      HTMLElement & { value: string; options: Array<{ value: string; name: string; selected?: boolean }> }
    >("uui-select#customer-preferred-culture");
    expect(cultureSelect).not.toBeNull();
    expect(cultureSelect!.options.map((o) => o.value)).toEqual(["", "en-GB", "fr-FR"]);
    expect(cultureSelect!.options.find((o) => o.value === "fr-FR")?.selected).toBe(true);

    // Change via real DOM event back to Store default ("")
    cultureSelect!.value = "";
    cultureSelect!.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    const access = el as unknown as { _handleSave(): Promise<void> };
    await access._handleSave();

    expect(updateCustomerMock).toHaveBeenCalledWith(
      "cust-culture",
      expect.objectContaining({
        clearPreferredCulture: true,
      }),
    );
  });

  it("Phase 3 (P1-05, P1-08 & P3-02): isolates inline address editor outside outer form, sends empty strings on update clear, shows inline errors, and renders label + address type + full country", async () => {
    const usAddress = {
      id: "addr-us",
      customerId: "cust-addr-fix",
      label: "US HQ",
      addressType: 1,
      addressTypeLabel: "Billing",
      isDefault: false,
      name: "Sam Buyer",
      company: "Acme Corp",
      addressOne: "100 Main St",
      addressTwo: "Floor 4",
      townCity: "New York",
      countyState: "New York",
      regionCode: "NY",
      postalCode: "10001",
      country: "United States",
      countryCode: "US",
      phone: "+1 212 555 0100",
      dateCreated: "2026-01-01T00:00:00Z",
      dateUpdated: "2026-01-01T00:00:00Z",
    };

    getCustomerAddressesMock.mockResolvedValue({ data: [usAddress] });
    getLocalityRegionsMock.mockImplementation(async (code: string) =>
      code === "US" ? { data: [{ regionCode: "NY", name: "New York" }] } : { data: [] },
    );
    updateCustomerAddressMock.mockResolvedValue({ data: { ...usAddress, countryCode: "GB", country: "United Kingdom", company: "", countyState: null, regionCode: null } });

    const el = new MerchelloCustomerEditModalElement();
    el.data = {
      customer: {
        id: "cust-addr-fix",
        email: "sam@example.com",
        firstName: "Sam",
        lastName: "Buyer",
        phone: null,
        notes: null,
        preferredCulture: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 0,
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

    // P3-02: Card shows both custom label AND address-type tag, plus full country name (not "US")
    const cardHeader = el.shadowRoot?.querySelector(".address-card-header")?.textContent ?? "";
    expect(cardHeader).toContain("US HQ");
    expect(cardHeader).toContain("Billing");
    const cardLines = el.shadowRoot?.querySelector(".address-lines")?.textContent ?? "";
    expect(cardLines).toContain("United States");

    // P1-08: Saved addresses box is OUTSIDE <form id="MerchelloCustomerEditForm">
    const form = el.shadowRoot?.querySelector("form#MerchelloCustomerEditForm");
    expect(form).not.toBeNull();
    expect(form!.querySelector(".address-list")).toBeNull();

    // Open edit form on US address
    const editBtn = Array.from(el.shadowRoot?.querySelectorAll(".address-card-actions uui-button") ?? []).find((b) =>
      b.textContent?.includes("Edit"),
    ) as HTMLElement;
    editBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Add address button is disabled while inline editor is open
    const addBtn = el.shadowRoot?.querySelector<HTMLElement>(".address-box-toolbar uui-button");
    expect(addBtn?.hasAttribute("disabled")).toBe(true);

    // P1-05: Clear company & phone and change country US -> GB, then press Enter inside address editor
    const access = el as unknown as {
      _handleAddressCountryChange(code: string): void;
      _updateAddressForm(patch: Record<string, unknown>): void;
    };
    access._handleAddressCountryChange("GB");
    access._updateAddressForm({ company: "", phone: "", addressTwo: "", postalCode: "SW1A 1AA" });
    await el.updateComplete;

    const line1Input = el.shadowRoot?.querySelector<HTMLElement>("#addr-line1");
    expect(line1Input).not.toBeNull();
    line1Input!.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Enter saved the inline address and NEVER submitted outer customer update
    expect(updateCustomerMock).not.toHaveBeenCalled();
    expect(updateCustomerAddressMock).toHaveBeenCalledWith(
      "cust-addr-fix",
      "addr-us",
      expect.objectContaining({
        company: "",
        phone: "",
        addressTwo: "",
        countyState: "",
        regionCode: "",
        countryCode: "GB",
        country: "United Kingdom",
      }),
    );

    // P1-08: Address load failure shows inline retryable error (never "No saved addresses recorded")
    getCustomerAddressesMock.mockResolvedValueOnce({ error: { message: "Addresses unavailable" } });
    await (el as unknown as { _loadAddresses(): Promise<void> })._loadAddresses();
    await el.updateComplete;

    const boxText = el.shadowRoot?.textContent ?? "";
    expect(boxText).toContain("Addresses unavailable");
    expect(boxText).not.toContain("No saved addresses recorded");
  });

  it("Phase 3: creates, edits, sets default, and deletes saved customer addresses", async () => {
    const initialAddress = {
      id: "addr-1",
      customerId: "cust-addr",
      label: "Home",
      addressType: 3,
      addressTypeLabel: "Both",
      isDefault: false,
      name: "Sam Buyer",
      company: null,
      addressOne: "10 Baker St",
      addressTwo: null,
      townCity: "London",
      countyState: null,
      regionCode: null,
      postalCode: "NW1 6XE",
      country: "United Kingdom",
      countryCode: "GB",
      phone: null,
      dateCreated: "2026-01-01T00:00:00Z",
      dateUpdated: "2026-01-01T00:00:00Z",
    };

    getCustomerAddressesMock
      .mockResolvedValueOnce({ data: [initialAddress] })
      .mockResolvedValueOnce({
        data: [
          initialAddress,
          { ...initialAddress, id: "addr-2", label: "Office", addressOne: "20 Fleet St", isDefault: true },
        ],
      })
      .mockResolvedValueOnce({
        data: [
          { ...initialAddress, isDefault: true },
          { ...initialAddress, id: "addr-2", label: "Office", addressOne: "20 Fleet St", isDefault: false },
        ],
      })
      .mockResolvedValueOnce({
        data: [
          { ...initialAddress, id: "addr-2", label: "Office", addressOne: "20 Fleet St", isDefault: false },
        ],
      });

    createCustomerAddressMock.mockResolvedValue({
      data: { ...initialAddress, id: "addr-2", label: "Office", addressOne: "20 Fleet St", isDefault: true },
    });
    updateCustomerAddressMock.mockResolvedValue({
      data: { ...initialAddress, isDefault: true },
    });
    deleteCustomerAddressMock.mockResolvedValue({ data: undefined });

    const el = new MerchelloCustomerEditModalElement();
    el.data = {
      customer: {
        id: "cust-addr",
        email: "sam@example.com",
        firstName: "Sam",
        lastName: "Buyer",
        phone: null,
        notes: null,
        preferredCulture: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 0,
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

    const access = el as unknown as {
      _addresses: typeof initialAddress[];
      _openAddAddressForm(): void;
      _handleAddressCountryChange(code: string): void;
      _updateAddressForm(patch: Record<string, unknown>): void;
      _handleSaveAddress(): Promise<void>;
      _handleSetDefaultAddress(addr: typeof initialAddress): Promise<void>;
      _handleDeleteAddress(addr: typeof initialAddress): Promise<void>;
    };

    access._openAddAddressForm();
    await new Promise((r) => setTimeout(r, 0));
    access._handleAddressCountryChange("GB");
    access._updateAddressForm({
      label: "Office",
      addressType: 1,
      isDefault: true,
      name: "Sam Buyer",
      addressOne: "20 Fleet St",
      townCity: "London",
      postalCode: "EC4Y 1AA",
    });
    await access._handleSaveAddress();

    expect(createCustomerAddressMock).toHaveBeenCalledWith(
      "cust-addr",
      expect.objectContaining({
        label: "Office",
        addressType: 1,
        isDefault: true,
        addressOne: "20 Fleet St",
        countryCode: "GB",
        country: "United Kingdom",
      }),
    );
    expect(access._addresses).toHaveLength(2);

    await access._handleSetDefaultAddress(initialAddress);
    expect(updateCustomerAddressMock).toHaveBeenCalledWith(
      "cust-addr",
      "addr-1",
      expect.objectContaining({ isDefault: true }),
    );

    // Confirm modal is absent in test environment, so delete falls through directly
    await access._handleDeleteAddress(initialAddress);
    expect(deleteCustomerAddressMock).toHaveBeenCalledWith("cust-addr", "addr-1");
  });

  it("Phase 1 (P0-03 & P2-01): omits untouched acceptsMarketing during PendingConfirmation edit, shows pending badge, and wires Resend + Cancel pending", async () => {
    getCustomerAddressesMock.mockResolvedValue({ data: [] });
    updateCustomerMock.mockResolvedValue({
      data: {
        id: "cust-pending",
        email: "pending@example.com",
        firstName: "Updated",
        lastName: "Shopper",
        acceptsMarketing: false,
        marketingOptInLevel: 30,
      },
    });
    resendMarketingConfirmationMock.mockResolvedValue({
      data: {
        id: "cust-pending",
        email: "pending@example.com",
        acceptsMarketing: false,
        marketingOptInLevel: 30,
        marketingConsentSource: "checkout",
        acceptsMarketingUpdatedAtUtc: "2026-06-16T12:00:00Z",
      },
    });

    const el = new MerchelloCustomerEditModalElement();
    el.modalContext = { submit: vi.fn(), reject: vi.fn() } as unknown as typeof el.modalContext;
    el.data = {
      customer: {
        id: "cust-pending",
        email: "pending@example.com",
        firstName: "Pending",
        lastName: "Shopper",
        phone: null,
        notes: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 0,
        tags: [],
        isFlagged: false,
        acceptsMarketing: false,
        acceptsMarketingUpdatedAtUtc: "2026-06-15T10:30:00Z",
        marketingConsentSource: "checkout",
        marketingOptInLevel: 30,
        hasAccountTerms: false,
        paymentTermsDays: null,
        creditLimit: null,
      },
    };

    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // 1. Renders semantic pending status pill and localized source (no raw snake_case)
    const badge = el.shadowRoot?.querySelector(".marketing-status-badge--pending");
    expect(badge).not.toBeNull();
    expect(badge?.textContent?.trim()).toBe("Pending confirmation");

    const auditMeta = el.shadowRoot?.querySelector(".marketing-audit-meta")?.textContent ?? "";
    expect(auditMeta).toContain("Checkout");

    // 2. Editing an unrelated field (firstName) without touching Accepts Marketing MUST omit acceptsMarketing
    const access = el as unknown as {
      _firstName: string;
      _handleSave(): Promise<void>;
    };
    access._firstName = "Updated";
    await access._handleSave();

    expect(updateCustomerMock).toHaveBeenCalledTimes(1);
    const firstPayload = updateCustomerMock.mock.calls[0][1] as Record<string, unknown>;
    expect(firstPayload.firstName).toBe("Updated");
    expect(firstPayload.acceptsMarketing).toBeUndefined();

    // 3. Resend confirmation email button calls resendMarketingConfirmation
    const resendBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((btn) =>
      btn.textContent?.includes("Resend confirmation email"),
    ) as HTMLElement | undefined;
    expect(resendBtn).toBeDefined();
    resendBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(resendMarketingConfirmationMock).toHaveBeenCalledWith("cust-pending");

    // 4. Cancel pending button sends cancelPendingMarketingConfirmation: true
    updateCustomerMock.mockResolvedValueOnce({
      data: {
        id: "cust-pending",
        email: "pending@example.com",
        acceptsMarketing: false,
        marketingOptInLevel: 0,
        marketingConsentSource: "backoffice",
      },
    });
    const cancelPendingBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find((btn) =>
      btn.textContent?.includes("Cancel pending"),
    ) as HTMLElement | undefined;
    expect(cancelPendingBtn).toBeDefined();
    cancelPendingBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(updateCustomerMock).toHaveBeenLastCalledWith(
      "cust-pending",
      expect.objectContaining({
        acceptsMarketing: false,
        cancelPendingMarketingConfirmation: true,
      }),
    );
  });
});
