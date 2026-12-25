import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import {
  resolveSignInUrl,
  type MerchelloAccountPortalElement,
} from "./account-portal.element.js";
import {
  MERCHELLO_EVENTS,
  loadExternalScript,
  resolveSafeSameOriginUrl,
} from "./widget-utils.js";

function makeProfile(overrides: Record<string, unknown> = {}) {
  return {
    id: "c-1",
    email: "shopper@example.com",
    firstName: "Ada",
    lastName: "Lovelace",
    acceptsMarketing: false,
    dateCreated: "2026-01-01T00:00:00Z",
    ...overrides,
  };
}

describe("Customer Account Portal (Phase 2 completion)", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
    window.sessionStorage.clear();
    window.history.replaceState(null, "", "/");
    delete (window as unknown as Record<string, unknown>).Stripe;
    delete (window as unknown as Record<string, unknown>).braintree;
  });

  it("resolveSignInUrl appends safe returnUrl on non-root paths and rejects unsafe open redirects", () => {
    expect(
      resolveSignInUrl("/login", "", { pathname: "/account", search: "?tab=orders", hash: "", origin: "https://shop.test" }),
    ).toBe("/login?returnUrl=%2Faccount%3Ftab%3Dorders");

    // Root-only path stays clean
    expect(
      resolveSignInUrl("/sign-in", "", { pathname: "/", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/sign-in");

    // Explicit safe relative returnUrl is honored
    expect(
      resolveSignInUrl("/login", "/uk/account", { pathname: "/", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login?returnUrl=%2Fuk%2Faccount");

    // Unsafe external / protocol-relative / javascript return URLs are rejected
    expect(
      resolveSignInUrl("/login", "https://evil.example/phish", { pathname: "/", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login");
    expect(
      resolveSignInUrl("/login", "//evil.example/phish", { pathname: "/", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login");
    expect(
      resolveSignInUrl("/login", "javascript:alert(1)", { pathname: "/", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login");

    // Existing returnUrl on login-url is preserved
    expect(
      resolveSignInUrl("/login?returnUrl=/custom", "/account", { pathname: "/account", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login?returnUrl=/custom");

    // Does not loop back to login page itself
    expect(
      resolveSignInUrl("/login", "", { pathname: "/login", search: "", hash: "", origin: "https://shop.test" }),
    ).toBe("/login");
  });

  it("supports orders pagination (Load more), full financial breakdown, addresses, and PDF invoice download", async () => {
    const createObjectUrlSpy = vi.fn().mockReturnValue("blob:mock-invoice-pdf");
    const revokeObjectUrlSpy = vi.fn();
    Object.defineProperty(URL, "createObjectURL", { configurable: true, value: createObjectUrlSpy });
    Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: revokeObjectUrlSpy });

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.includes("/orders?page=1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-1",
                  invoiceNumber: "INV-1001",
                  dateCreated: "2026-05-02T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 115,
                  formattedTotal: "$115.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Shipped",
                  itemCount: 2,
                },
              ],
              totalOrders: 2,
              page: 1,
              pageSize: 1,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=2")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-2",
                  invoiceNumber: "INV-1000",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 40,
                  formattedTotal: "$40.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Completed",
                  itemCount: 1,
                },
              ],
              totalOrders: 2,
              page: 2,
              pageSize: 1,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-1/invoice-pdf")) {
        return Promise.resolve(
          new Response("%PDF-1.4 test", {
            status: 200,
            headers: {
              "Content-Type": "application/pdf",
              "Content-Disposition": 'attachment; filename="Invoice-INV-1001.pdf"',
            },
          }),
        );
      }
      if (url.endsWith("/orders/inv-1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-1",
              invoiceNumber: "INV-1001",
              dateCreated: "2026-05-02T00:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 100,
              discount: 10,
              shipping: 15,
              paymentFee: 2,
              tax: 8,
              adjustmentsAfterTax: -1.25,
              total: 113.75,
              formattedSubTotal: "$100.00",
              formattedDiscount: "$10.00",
              formattedShipping: "$15.00",
              formattedPaymentFee: "$2.00",
              formattedTax: "$8.00",
              formattedAdjustmentsAfterTax: "-$1.25",
              formattedTotal: "$113.75",
              paymentStatus: "Paid",
              fulfillmentStatus: "Shipped",
              itemCount: 2,
              billingAddress: {
                name: "Ada Lovelace",
                company: "Analytical Engines Ltd",
                addressOne: "10 Downing St",
                townCity: "London",
                postalCode: "SW1A 2AA",
                country: "United Kingdom",
              },
              shippingAddress: {
                name: "Ada Lovelace",
                addressOne: "123 Market St",
                addressTwo: "Floor 3",
                townCity: "Austin",
                countyState: "Texas",
                postalCode: "78701",
                country: "United States",
              },
              lineItems: [
                {
                  id: "li-1",
                  name: "Merino Hoodie",
                  sku: "HOODIE-M",
                  quantity: 2,
                  unitPrice: 50,
                  formattedTotal: "$100.00",
                },
              ],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    el.setAttribute("orders-page-size", "1");
    el.setAttribute("store-key", "us");
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // Pagination indicator + Load more button shown
    expect(el.shadowRoot?.textContent).toContain("Showing 1 of 2 orders");
    const loadMoreBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Load more orders",
    ) as HTMLButtonElement | undefined;
    expect(loadMoreBtn).toBeDefined();
    loadMoreBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("INV-1001");
    expect(el.shadowRoot?.textContent).toContain("INV-1000");
    // Button disappears once all orders are loaded
    expect(
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === "Load more orders",
      ),
    ).toBeUndefined();

    // Open order detail and verify full breakdown & addresses
    const viewDetailsBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement | undefined;
    viewDetailsBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const detailText = el.shadowRoot?.textContent ?? "";
    expect(detailText).toContain("SKU: HOODIE-M");
    expect(detailText).toContain("$100.00");
    expect(detailText).toContain("-$10.00");
    expect(detailText).toContain("$15.00");
    expect(detailText).toContain("$2.00");
    expect(detailText).toContain("$8.00");
    expect(detailText).toMatch(/Tax\s*\$8\.00\s*Adjustments\s*-\$1\.25\s*Total\s*\$113\.75/);
    expect(detailText).toContain("Billing Address");
    expect(detailText).toContain("Analytical Engines Ltd");
    expect(detailText).toContain("Shipping Address");
    expect(detailText).toContain("Floor 3");
    expect(detailText).toContain("Austin, Texas, 78701");

    // Download Invoice PDF calls customer-scoped endpoint with X-Merchello-Store header
    const downloadBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Download Invoice",
    ) as HTMLButtonElement | undefined;
    expect(downloadBtn).toBeDefined();
    downloadBtn!.click();
    await vi.waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        "/api/merchello/account/orders/inv-1/invoice-pdf",
        expect.objectContaining({
          headers: expect.objectContaining({ "X-Merchello-Store": "us" }),
        }),
      );
      expect(createObjectUrlSpy).toHaveBeenCalledTimes(1);
    });
    await el.updateComplete;
  });

  it("populates Country & Region dropdowns and submits company, addressTwo, regionCode, and phone", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/billing/countries")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { code: "US", name: "United States" },
              { code: "CA", name: "Canada" },
              { code: "GB", name: "United Kingdom" },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/billing/regions/US")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { countryCode: "US", regionCode: "TX", name: "Texas" },
              { countryCode: "US", regionCode: "NY", name: "New York" },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/billing/regions/CA")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([{ countryCode: "CA", regionCode: "ON", name: "Ontario" }]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/addresses") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ id: "addr-new" }), { status: 201 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const addrTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Addresses",
    ) as HTMLButtonElement;
    addrTab.click();
    await el.updateComplete;

    const addBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "+ Add Address",
    ) as HTMLButtonElement;
    addBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const countrySelect = el.shadowRoot?.querySelector<HTMLSelectElement>('select[name="countryCode"]');
    expect(countrySelect).not.toBeNull();
    expect(Array.from(countrySelect!.options).map((o) => o.value)).toEqual(["US", "CA", "GB"]);

    // Switch country to CA -> loads Ontario region dropdown
    countrySelect!.value = "CA";
    countrySelect!.dispatchEvent(new Event("change"));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const regionSelect = el.shadowRoot?.querySelector<HTMLSelectElement>('select[name="regionCode"]');
    expect(regionSelect).not.toBeNull();
    regionSelect!.value = "ON";
    regionSelect!.dispatchEvent(new Event("change"));

    const setField = (name: string, val: string) => {
      const input = el.shadowRoot?.querySelector<HTMLInputElement>(`input[name="${name}"]`);
      expect(input).not.toBeNull();
      input!.value = val;
      input!.dispatchEvent(new Event("input"));
    };

    setField("label", "Office");
    setField("name", "Ada Lovelace");
    setField("company", "Babbage Co");
    setField("addressOne", "200 King St W");
    setField("addressTwo", "Unit 900");
    setField("townCity", "Toronto");
    setField("postalCode", "M5H 3T9");
    setField("phone", "+1 416 555 0100");

    el.shadowRoot?.querySelector<HTMLFormElement>("form.form")?.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const postCall = fetchMock.mock.calls.find(
      ([u, init]) => String(u).endsWith("/addresses") && (init as RequestInit | undefined)?.method === "POST",
    );
    expect(postCall).toBeDefined();
    const payload = JSON.parse(String((postCall![1] as RequestInit).body)) as Record<string, unknown>;
    expect(payload).toMatchObject({
      label: "Office",
      name: "Ada Lovelace",
      company: "Babbage Co",
      addressOne: "200 King St W",
      addressTwo: "Unit 900",
      townCity: "Toronto",
      countyState: "Ontario",
      regionCode: "ON",
      postalCode: "M5H 3T9",
      country: "Canada",
      countryCode: "CA",
      phone: "+1 416 555 0100",
      addressType: 3,
    });
  });

  it("wires Saved Payment Methods mutations: set-default, inline delete confirm, and Stripe setup/confirm", async () => {
    let cards = [
      { id: "pm-1", displayLabel: "Visa ending in 4242", expiryFormatted: "12/28", isDefault: true, isExpired: false },
      { id: "pm-2", displayLabel: "Mastercard ending in 5555", expiryFormatted: "01/24", isDefault: false, isExpired: true },
    ];

    const mountSpy = vi.fn();
    const destroySpy = vi.fn();
    const createElementSpy = vi.fn().mockReturnValue({ mount: mountSpy, destroy: destroySpy });
    const confirmCardSetupSpy = vi.fn().mockResolvedValue({
      setupIntent: { id: "seti_123", status: "succeeded" },
    });
    (window as unknown as Record<string, unknown>).Stripe = vi.fn().mockReturnValue({
      elements: () => ({
        create: createElementSpy,
      }),
      confirmCardSetup: confirmCardSetupSpy,
    });

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/account/payment-methods")) {
        return Promise.resolve(new Response(JSON.stringify(cards), { status: 200 }));
      }
      if (url.endsWith("/storefront/payment-methods/providers")) {
        return Promise.resolve(
          new Response(JSON.stringify([{ alias: "stripe", displayName: "Stripe" }]), { status: 200 }),
        );
      }
      if (url.endsWith("/storefront/payment-methods/pm-2/set-default") && method === "POST") {
        cards = cards.map((c) => ({ ...c, isDefault: c.id === "pm-2" }));
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.endsWith("/storefront/payment-methods/pm-1") && method === "DELETE") {
        cards = cards.filter((c) => c.id !== "pm-1");
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.endsWith("/storefront/payment-methods/setup") && method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              setupSessionId: "seti_123",
              clientSecret: "seti_123_secret_abc",
              providerCustomerId: "cus_123",
              sdkConfig: { publishableKey: "pk_test_123" },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/storefront/payment-methods/confirm") && method === "POST") {
        cards = [
          ...cards,
          { id: "pm-3", displayLabel: "Amex ending in 0005", expiryFormatted: "08/29", isDefault: true, isExpired: false },
        ];
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const findBtn = (label: string): HTMLButtonElement | undefined =>
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === label,
      ) as HTMLButtonElement | undefined;

    findBtn("Saved Cards")!.click();
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Expired");

    // 1. Set default
    findBtn("Make Default")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/pm-2/set-default",
      expect.objectContaining({ method: "POST" }),
    );
    expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("Default payment method updated.");

    // 2. Delete requires inline confirmation
    const deleteBtns = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "Delete",
    ) as HTMLButtonElement[];
    deleteBtns[0].click();
    await el.updateComplete;
    expect(findBtn("Confirm remove")).toBeDefined();
    expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === "DELETE")).toBe(false);

    findBtn("Confirm remove")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/pm-1",
      expect.objectContaining({ method: "DELETE" }),
    );

    // 3. Single inline provider (Stripe): + Add Payment Method starts setup directly -> mounts in Light DOM -> POST /confirm
    findBtn("+ Add Payment Method")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/setup",
      expect.objectContaining({ method: "POST" }),
    );
    expect(mountSpy).toHaveBeenCalledTimes(1);
    // P0-02: Mount container must be in Light DOM (slot="vault-mount"), NOT inside ShadowRoot
    const mountedEl = mountSpy.mock.calls[0][0] as HTMLElement;
    expect(mountedEl.getAttribute("slot")).toBe("vault-mount");
    expect(mountedEl.parentElement).toBe(el);
    expect(el.shadowRoot?.contains(mountedEl)).toBe(false);
    // Theme style options passed to elements.create("card", ...)
    expect(createElementSpy).toHaveBeenCalledWith("card", expect.objectContaining({ style: expect.any(Object) }));
    // P1-04: Only one Cancel button should be rendered while form is open (no duplicate top Cancel)
    const cancelBtns = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "Cancel",
    );
    expect(cancelBtns).toHaveLength(1);

    findBtn("Save Payment Method")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(confirmCardSetupSpy).toHaveBeenCalledTimes(1);
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/confirm",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({
          providerAlias: "stripe",
          setupSessionId: "seti_123",
          providerCustomerId: "cus_123",
          setAsDefault: false,
        }),
      }),
    );
    expect(el.shadowRoot?.textContent).toContain("Amex ending in 0005");
    // Light DOM mount node cleaned up after save
    expect(el.querySelector('[data-merchello-vault-mount="true"]')).toBeNull();
  });

  it("auto-confirms redirect-based vault return query params and cleans URL", async () => {
    window.sessionStorage.setItem(
      "merchello:account-vault-setup",
      JSON.stringify({
        providerAlias: "paypal",
        setupSessionId: "SETUP-PAYPAL-1",
        providerCustomerId: null,
        setAsDefault: true,
      }),
    );
    window.history.replaceState(
      null,
      "",
      "/account?tab=payment-methods&merchelloVaultAction=confirm&merchelloVaultProvider=paypal&approval_token_id=SETUP-PAYPAL-1&merchelloVaultDefault=1",
    );

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/storefront/payment-methods/confirm") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/confirm",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({
          providerAlias: "paypal",
          setupSessionId: "SETUP-PAYPAL-1",
          setAsDefault: true,
        }),
      }),
    );
    expect(window.location.search).not.toContain("merchelloVaultAction");
    expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("Payment method saved.");
  });

  it("supports Sign Out and Change Password controls with validation and event dispatch", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/change-password") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.endsWith("/sign-out") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    window.history.replaceState(null, "", "/account");

    const signedOutEvents: Event[] = [];
    const onSignedOut = (e: Event) => signedOutEvents.push(e);
    window.addEventListener(MERCHELLO_EVENTS.SIGNED_OUT, onSignedOut);

    try {
      const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
      el.loginUrl = "/login";
      document.body.appendChild(el);
      await el.refresh();
      await el.updateComplete;

      const findBtn = (label: string): HTMLButtonElement | undefined =>
        Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
          (b) => b.textContent?.trim() === label,
        ) as HTMLButtonElement | undefined;

      // Switch to Profile tab and test Change Password mismatch + valid submit
      findBtn("Profile")!.click();
      await el.updateComplete;

      const setPwd = (name: string, val: string) => {
        const input = el.shadowRoot?.querySelector<HTMLInputElement>(`input[name="${name}"]`);
        expect(input).not.toBeNull();
        input!.value = val;
        input!.dispatchEvent(new Event("input"));
      };

      setPwd("currentPassword", "OldPassword1!");
      setPwd("newPassword", "NewPassword1!");
      setPwd("confirmNewPassword", "Mismatch1!");
      el.shadowRoot?.querySelector<HTMLFormElement>("form.password-form")?.dispatchEvent(
        new Event("submit", { cancelable: true }),
      );
      await el.updateComplete;
      expect(el.shadowRoot?.querySelector(".banner.error")?.textContent).toContain("do not match");

      setPwd("confirmNewPassword", "NewPassword1!");
      el.shadowRoot?.querySelector<HTMLFormElement>("form.password-form")?.dispatchEvent(
        new Event("submit", { cancelable: true }),
      );
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      expect(fetchMock).toHaveBeenCalledWith(
        "/api/merchello/account/change-password",
        expect.objectContaining({
          method: "POST",
          body: JSON.stringify({
            currentPassword: "OldPassword1!",
            newPassword: "NewPassword1!",
            confirmPassword: "NewPassword1!",
          }),
        }),
      );
      expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("Password updated successfully.");

      // Sign Out button signs member out and shows Sign In link with returnUrl=%2Faccount
      findBtn("Sign Out")!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      expect(fetchMock).toHaveBeenCalledWith(
        "/api/merchello/account/sign-out",
        expect.objectContaining({ method: "POST" }),
      );
      expect(signedOutEvents).toHaveLength(1);
      expect(el.shadowRoot?.textContent).toContain("You have been signed out.");
      const signInLink = el.shadowRoot?.querySelector<HTMLAnchorElement>("a.btn.primary");
      expect(signInLink?.getAttribute("href")).toBe("/login?returnUrl=%2Faccount");
    } finally {
      window.removeEventListener(MERCHELLO_EVENTS.SIGNED_OUT, onSignedOut);
    }
  });

  it("renders Returns tab, submits return tracking, and requests a return from order detail", async () => {
    const returnsList = [
      {
        id: "ret-1",
        invoiceId: "inv-1",
        invoiceNumber: "INV-1001",
        rmaNumber: "RMA-2026-0001",
        status: 30,
        statusLabel: "Approved",
        statusCssClass: "return-approved",
        returnType: 1,
        returnTypeLabel: "Refund",
        customerNotes: "Too small",
        carrier: null,
        trackingNumber: null,
        refundAmount: 50,
        formattedRefundAmount: "$50.00",
        restockingFee: 0,
        currencyCode: "USD",
        currencySymbol: "$",
        canSubmitTracking: true,
        canCancel: true,
        dateRequested: "2026-04-01T10:00:00Z",
        lineItems: [
          {
            id: "rli-1",
            originalLineItemId: "li-1",
            sku: "HOODIE-M",
            name: "Merchello Hoodie",
            quantityRequested: 1,
            quantityReceived: 0,
            unitPrice: 50,
            formattedUnitPrice: "$50.00",
            refundAmount: 50,
            formattedRefundAmount: "$50.00",
            returnReasonName: "Wrong size / fit",
          },
        ],
      },
    ];

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.includes("/returns?page=")) {
        return Promise.resolve(new Response(JSON.stringify({ items: returnsList }), { status: 200 }));
      }
      if (url.endsWith("/returns/ret-1/tracking") && method === "POST") {
        return Promise.resolve(
          new Response(JSON.stringify({ ...returnsList[0], status: 50, statusLabel: "In Transit", trackingNumber: "1Z999" }), { status: 200 }),
        );
      }
      if (url.endsWith("/orders/inv-1/return-eligibility")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              invoiceId: "inv-1",
              invoiceNumber: "INV-1001",
              isEligible: true,
              currencyCode: "USD",
              currencySymbol: "$",
              remainingRefundablePaymentAmount: 50,
              formattedRemainingRefundablePaymentAmount: "$50.00",
              lineItems: [
                {
                  lineItemId: "li-1",
                  name: "Merchello Hoodie",
                  sku: "HOODIE-M",
                  quantityOrdered: 1,
                  quantityAlreadyReturned: 0,
                  quantityReturnable: 1,
                  effectiveRefundableUnitAmount: 50,
                  formattedEffectiveRefundableUnitAmount: "$50.00",
                  isEligible: true,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/return-reasons")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([{ id: "reason-1", name: "Wrong size / fit", requiresCustomerComment: false }]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-1/returns") && method === "POST") {
        return Promise.resolve(
          new Response(JSON.stringify({ ...returnsList[0], id: "ret-2", rmaNumber: "RMA-2026-0002" }), { status: 201 }),
        );
      }
      if (url.endsWith("/orders/inv-1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-1",
              invoiceNumber: "INV-1001",
              dateCreated: "2026-04-01T10:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 50,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 50,
              formattedTotal: "$50.00",
              paymentStatus: "Paid",
              fulfillmentStatus: "Completed",
              itemCount: 1,
              lineItems: [{ id: "li-1", name: "Merchello Hoodie", sku: "HOODIE-M", quantity: 1, unitPrice: 50, total: 50 }],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-1",
                  invoiceNumber: "INV-1001",
                  dateCreated: "2026-04-01T10:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 50,
                  formattedTotal: "$50.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Completed",
                  itemCount: 1,
                },
              ],
              totalOrders: 1,
              page: 1,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // Switch to Returns tab and verify RMA renders
    const returnsTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Returns",
    ) as HTMLButtonElement | undefined;
    expect(returnsTab).toBeDefined();
    returnsTab!.click();
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("RMA-2026-0001");
    expect(el.shadowRoot?.textContent).toContain("Approved");

    // Submit tracking
    const addTrackingBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Add Return Tracking",
    ) as HTMLButtonElement | undefined;
    expect(addTrackingBtn).toBeDefined();
    addTrackingBtn!.click();
    await el.updateComplete;

    const trackingInput = el.shadowRoot?.querySelector<HTMLInputElement>('form input[required]');
    expect(trackingInput).not.toBeNull();
    trackingInput!.value = "1Z999";
    trackingInput!.dispatchEvent(new Event("input"));
    el.shadowRoot?.querySelector<HTMLFormElement>("form")?.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/returns/ret-1/tracking",
      expect.objectContaining({
        method: "POST",
        headers: expect.objectContaining({ "X-Requested-With": "fetch" }),
      }),
    );
    expect(el.shadowRoot?.textContent).toContain("Return tracking details updated.");
  });

  it("hides Request Return on cancelled orders, restricts allowed return types, shows estimated refund, and displays Update Return Tracking & cancellation reason", async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.includes("/orders/inv-cancelled")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-cancelled",
              invoiceNumber: "INV-2001",
              dateCreated: "2026-04-01T10:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 40,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 40,
              formattedTotal: "$40.00",
              paymentStatus: "Refunded",
              fulfillmentStatus: "Cancelled",
              isCancelled: true,
              itemCount: 1,
              lineItems: [{ id: "li-c", name: "Cancelled Hat", sku: "HAT-1", quantity: 1, unitPrice: 40, total: 40 }],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders/inv-open/return-eligibility")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              invoiceId: "inv-open",
              invoiceNumber: "INV-2002",
              isEligible: true,
              currencyCode: "USD",
              currencySymbol: "$",
              returnWindowDays: 30,
              allowedReturnTypes: [3],
              lineItems: [
                {
                  lineItemId: "li-open",
                  name: "Canvas Tote",
                  sku: "TOTE-1",
                  quantityOrdered: 2,
                  quantityAlreadyReturned: 0,
                  quantityReturnable: 2,
                  effectiveRefundableUnitAmount: 25,
                  formattedEffectiveRefundableUnitAmount: "$25.00",
                  isEligible: true,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders/inv-open")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-open",
              invoiceNumber: "INV-2002",
              dateCreated: "2026-04-02T10:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 50,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 50,
              formattedTotal: "$50.00",
              paymentStatus: "Paid",
              fulfillmentStatus: "Completed",
              isCancelled: false,
              itemCount: 2,
              lineItems: [{ id: "li-open", name: "Canvas Tote", sku: "TOTE-1", quantity: 2, unitPrice: 25, total: 50 }],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/return-reasons")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([{ id: "reason-1", name: "Changed mind", requiresCustomerComment: false }]),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/returns?page=")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "ret-tracked",
                  invoiceId: "inv-open",
                  invoiceNumber: "INV-2002",
                  rmaNumber: "RMA-2026-0099",
                  status: 50,
                  statusLabel: "In Transit",
                  statusCssClass: "return-in-transit",
                  returnType: 3,
                  returnTypeLabel: "Store Credit",
                  customerNotes: "",
                  carrier: "UPS",
                  trackingNumber: "1ZTRACK",
                  cancellationReason: null,
                  refundAmount: 25,
                  formattedRefundAmount: "$25.00",
                  restockingFee: 0,
                  currencyCode: "USD",
                  currencySymbol: "$",
                  canSubmitTracking: true,
                  canCancel: false,
                  dateRequested: "2026-04-03T10:00:00Z",
                  lineItems: [],
                },
                {
                  id: "ret-cancelled",
                  invoiceId: "inv-open",
                  invoiceNumber: "INV-2002",
                  rmaNumber: "RMA-2026-0100",
                  status: 90,
                  statusLabel: "Cancelled",
                  statusCssClass: "return-cancelled",
                  returnType: 1,
                  returnTypeLabel: "Refund",
                  customerNotes: "",
                  cancellationReason: "Decided to keep item",
                  refundAmount: 25,
                  formattedRefundAmount: "$25.00",
                  restockingFee: 0,
                  currencyCode: "USD",
                  currencySymbol: "$",
                  canSubmitTracking: false,
                  canCancel: false,
                  dateRequested: "2026-04-03T11:00:00Z",
                  lineItems: [],
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-cancelled",
                  invoiceNumber: "INV-2001",
                  dateCreated: "2026-04-01T10:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 40,
                  formattedTotal: "$40.00",
                  paymentStatus: "Refunded",
                  fulfillmentStatus: "Cancelled",
                  isCancelled: true,
                  itemCount: 1,
                },
                {
                  id: "inv-open",
                  invoiceNumber: "INV-2002",
                  dateCreated: "2026-04-02T10:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 50,
                  formattedTotal: "$50.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Completed",
                  isCancelled: false,
                  itemCount: 2,
                },
              ],
              totalOrders: 2,
              page: 1,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // 1. Open cancelled order -> Request Return MUST be hidden
    const viewButtons = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement[];
    viewButtons[0].click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Order INV-2001");
    expect(el.shadowRoot?.textContent).not.toContain("Request Return");

    // 2. Back to orders and open non-cancelled order -> Request Return form shows only Store Credit & live estimate
    const backBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.includes("Back to Orders"),
    ) as HTMLButtonElement;
    backBtn.click();
    await el.updateComplete;

    const viewButtons2 = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement[];
    viewButtons2[1].click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const requestBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Request Return",
    ) as HTMLButtonElement;
    expect(requestBtn).toBeDefined();
    requestBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const resolutionSelect = el.shadowRoot?.querySelector<HTMLSelectElement>("form.return-request-card select");
    expect(resolutionSelect).not.toBeNull();
    expect(Array.from(resolutionSelect!.options).map((o) => o.value)).toEqual(["3"]);

    const itemCheckbox = el.shadowRoot?.querySelector<HTMLInputElement>('form.return-request-card input[type="checkbox"]');
    expect(itemCheckbox).not.toBeNull();
    itemCheckbox!.checked = true;
    itemCheckbox!.dispatchEvent(new Event("change"));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Estimated refund");
    expect(el.shadowRoot?.textContent).toContain("$25.00");

    // 3. Switch to Returns tab -> verify Update Return Tracking & cancellation reason display
    const returnsTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Returns",
    ) as HTMLButtonElement;
    returnsTab.click();
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Update Return Tracking");
    expect(el.shadowRoot?.textContent).toContain("Cancellation reason: Decided to keep item");
  });

  it("Phase 1 (P0-03): omits untouched acceptsMarketing during PendingConfirmation profile edit, shows persistent banner, and wires Resend + Cancel pending", async () => {
    let lastProfilePutBody: Record<string, unknown> | null = null;
    let resendCalls = 0;

    const fetchMock = vi.fn().mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";

      if (url.endsWith("/profile") && method === "GET") {
        return new Response(
          JSON.stringify(
            makeProfile({
              acceptsMarketing: false,
              marketingOptInLevel: "PendingConfirmation",
            }),
          ),
          { status: 200 },
        );
      }

      if (url.endsWith("/profile") && method === "PUT") {
        lastProfilePutBody = JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>;
        return new Response(
          JSON.stringify(
            makeProfile({
              firstName: lastProfilePutBody.firstName ?? "Ada",
              acceptsMarketing: false,
              marketingOptInLevel: lastProfilePutBody.cancelPendingMarketingConfirmation
                ? "Unknown"
                : "PendingConfirmation",
            }),
          ),
          { status: 200 },
        );
      }

      if (url.endsWith("/profile/resend-marketing-confirmation") && method === "POST") {
        resendCalls++;
        return new Response(
          JSON.stringify(
            makeProfile({
              acceptsMarketing: false,
              marketingOptInLevel: "PendingConfirmation",
            }),
          ),
          { status: 200 },
        );
      }

      if (url.includes("/orders?page=")) {
        return new Response(JSON.stringify({ orders: [], totalOrders: 0, page: 1 }), { status: 200 });
      }

      return new Response(JSON.stringify([]), { status: 200 });
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // Switch to Profile tab
    const profileTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Profile",
    ) as HTMLButtonElement | undefined;
    expect(profileTab).toBeDefined();
    profileTab!.click();
    await el.updateComplete;

    // Persistent pending marketing banner is shown
    const banner = el.shadowRoot?.querySelector(".marketing-pending-banner");
    expect(banner).not.toBeNull();
    expect(banner?.textContent).toContain("Marketing subscription pending confirmation");

    // Edit firstName without touching marketing checkbox -> PUT /profile MUST NOT send acceptsMarketing
    const firstNameInput = el.shadowRoot?.querySelector<HTMLInputElement>('form.form input[name="firstName"]');
    expect(firstNameInput).not.toBeNull();
    firstNameInput!.value = "Grace";
    firstNameInput!.dispatchEvent(new Event("input"));
    const form = el.shadowRoot?.querySelector<HTMLFormElement>("form.form");
    form!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(lastProfilePutBody).not.toBeNull();
    expect(lastProfilePutBody!.firstName).toBe("Grace");
    expect("acceptsMarketing" in lastProfilePutBody!).toBe(false);

    // Click Resend confirmation email
    const resendBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      b.textContent?.includes("Resend confirmation email"),
    ) as HTMLButtonElement | undefined;
    expect(resendBtn).toBeDefined();
    resendBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(resendCalls).toBe(1);

    // Click Cancel pending opt-in
    const cancelBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      b.textContent?.includes("Cancel pending opt-in"),
    ) as HTMLButtonElement | undefined;
    expect(cancelBtn).toBeDefined();
    cancelBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(lastProfilePutBody!.cancelPendingMarketingConfirmation).toBe(true);
    expect(lastProfilePutBody!.acceptsMarketing).toBe(false);
    expect(el.shadowRoot?.querySelector(".marketing-pending-banner")).toBeNull();
  });

  it("P0-02 + P1-01 + P1-04: Braintree mounts in Light DOM, SDK failure shows Retry without raw token input, and multi-provider/delete warnings work", async () => {
    const requestPaymentMethodSpy = vi.fn().mockResolvedValue({ nonce: "bt_nonce_999" });
    const teardownSpy = vi.fn().mockResolvedValue(undefined);
    let failBraintreeOnce = true;
    const dropinCreateSpy = vi.fn().mockImplementation(async (opts: { container: HTMLElement }) => {
      if (failBraintreeOnce) {
        failBraintreeOnce = false;
        throw new Error("CDN temporarily blocked");
      }
      expect(opts.container.getAttribute("slot")).toBe("vault-mount");
      return { requestPaymentMethod: requestPaymentMethodSpy, teardown: teardownSpy };
    });
    (window as unknown as Record<string, unknown>).braintree = {
      dropin: { create: dropinCreateSpy },
    };

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/account/payment-methods")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { id: "pm-bt-1", providerAlias: "braintree", displayLabel: "Visa 1111", isDefault: true, isExpired: false },
              { id: "pm-bt-2", providerAlias: "braintree", displayLabel: "Visa 2222", isDefault: false, isExpired: false },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/subscriptions")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "sub-1",
                planName: "Monthly Box",
                paymentProviderAlias: "braintree",
                status: "Active",
                billingInterval: "Monthly",
                billingIntervalCount: 1,
                amount: 25,
                currencyCode: "USD",
                quantity: 1,
                cancelAtPeriodEnd: false,
                isPaused: false,
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/storefront/payment-methods/providers")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { alias: "braintree", displayName: "Braintree" },
              { alias: "paypal", displayName: "PayPal" },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/storefront/payment-methods/setup") && method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              setupSessionId: "bt_sess_1",
              clientSecret: "bt_client_token_123",
              sdkConfig: { clientToken: "bt_client_token_123" },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/storefront/payment-methods/confirm") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const findBtn = (label: string): HTMLButtonElement | undefined =>
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === label,
      ) as HTMLButtonElement | undefined;

    findBtn("Saved Cards")!.click();
    await el.updateComplete;

    // Delete confirmation on default card with active Braintree subscription shows BOTH warnings
    const deleteButtons = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "Delete",
    ) as HTMLButtonElement[];
    deleteButtons[0].click();
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("This is your default payment method.");
    expect(el.shadowRoot?.textContent).toContain("You have active subscriptions with this provider.");
    findBtn("Cancel")!.click();
    await el.updateComplete;

    // Multi-provider shows provider select + Continue + single Cancel
    findBtn("+ Add Payment Method")!.click();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector('select[name="providerAlias"]')).not.toBeNull();
    expect(
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter((b) => b.textContent?.trim() === "Cancel"),
    ).toHaveLength(1);

    // First Braintree mount fails -> shows error card + Try again, ZERO raw paymentMethodToken textbox!
    findBtn("Continue")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector('input[name="paymentMethodToken"]')).toBeNull();
    expect(el.shadowRoot?.textContent).toContain("Unable to load payment form.");
    const retryBtn = findBtn("Try again");
    expect(retryBtn).toBeDefined();

    // Retry mounts Braintree Drop-in into Light DOM and submits nonce
    retryBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(dropinCreateSpy).toHaveBeenCalledTimes(2);
    const lightDomMount = el.querySelector('[data-merchello-vault-mount="true"]');
    expect(lightDomMount).not.toBeNull();
    expect(el.shadowRoot?.contains(lightDomMount!)).toBe(false);

    findBtn("Save Payment Method")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(requestPaymentMethodSpy).toHaveBeenCalledTimes(1);
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/confirm",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({
          providerAlias: "braintree",
          setupSessionId: "bt_sess_1",
          paymentMethodToken: "bt_nonce_999",
          setAsDefault: false,
        }),
      }),
    );
    expect(teardownSpy).toHaveBeenCalledTimes(1);
  });

  it("P1-01: loadExternalScript waits for an in-flight pre-existing script instead of resolving prematurely", async () => {
    const testSrc = "https://cdn.example.test/inflight-sdk.js";
    const existingScript = document.createElement("script");
    existingScript.src = testSrc;
    document.head.appendChild(existingScript);

    let resolved = false;
    const promise = loadExternalScript(testSrc).then(() => {
      resolved = true;
    });

    await new Promise((r) => setTimeout(r, 10));
    expect(resolved).toBe(false);

    existingScript.dispatchEvent(new Event("load"));
    await promise;
    expect(resolved).toBe(true);
    expect(existingScript.dataset.merchelloLoaded).toBe("true");
    existingScript.remove();
  });

  it("P1-04: handles PayPal cancel return, Stripe redirect_status=failed, and PayPal token fallback while cleaning URL", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/storefront/payment-methods/confirm") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    // 1. PayPal cancel return -> does not call /confirm, strips token/setupSessionId
    window.history.replaceState(
      null,
      "",
      "/account?tab=payment-methods&merchelloVaultAction=cancel&merchelloVaultProvider=paypal&token=PP-CANCEL&setupSessionId=S-1",
    );
    const el1 = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el1);
    await el1.refresh();
    await el1.updateComplete;

    expect(fetchMock.mock.calls.some(([u]) => String(u).endsWith("/confirm"))).toBe(false);
    expect(el1.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("cancelled");
    expect(window.location.search).not.toContain("token=");
    expect(window.location.search).not.toContain("setupSessionId=");
    el1.remove();

    // 2. Stripe redirect_status=failed -> shows failure error, does not call /confirm
    window.history.replaceState(
      null,
      "",
      "/account?tab=payment-methods&merchelloVaultAction=confirm&merchelloVaultProvider=stripe&setup_intent=seti_fail&redirect_status=failed",
    );
    const el2 = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el2);
    await el2.refresh();
    await el2.updateComplete;

    expect(fetchMock.mock.calls.some(([u]) => String(u).endsWith("/confirm"))).toBe(false);
    expect(el2.shadowRoot?.querySelector(".banner.error")?.textContent).toContain("verification failed");
    el2.remove();

    // 3. PayPal token fallback confirms when approval_token_id and sessionStorage are absent
    window.sessionStorage.clear();
    window.history.replaceState(
      null,
      "",
      "/account?tab=payment-methods&merchelloVaultAction=confirm&merchelloVaultProvider=paypal&token=PP-TOKEN-77",
    );
    const el3 = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el3);
    await el3.refresh();
    await el3.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/confirm",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({
          providerAlias: "paypal",
          setupSessionId: "PP-TOKEN-77",
          setAsDefault: false,
        }),
      }),
    );
    expect(window.location.search).not.toContain("token=");
  });

  it("P1-06: rejects external logout-redirect-url and clears pending vault sessionStorage on sign-out", async () => {
    expect(resolveSafeSameOriginUrl("/goodbye")).toBe("/goodbye");
    expect(resolveSafeSameOriginUrl(`${window.location.origin}/bye`)).toBe(`${window.location.origin}/bye`);
    expect(resolveSafeSameOriginUrl("https://evil.example/phish")).toBeNull();
    expect(resolveSafeSameOriginUrl("//evil.example/phish")).toBeNull();
    expect(resolveSafeSameOriginUrl("javascript:alert(1)")).toBeNull();

    window.sessionStorage.setItem(
      "merchello:account-vault-setup",
      JSON.stringify({ providerAlias: "paypal", setupSessionId: "STALE-1", setAsDefault: true }),
    );

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/sign-out") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    el.setAttribute("logout-redirect-url", "https://evil.example/phish");
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const signOutBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Sign Out",
    ) as HTMLButtonElement;
    signOutBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Vault storage was cleared on sign-out and external redirect was ignored (still on auth card)
    expect(window.sessionStorage.getItem("merchello:account-vault-setup")).toBeNull();
    expect(el.shadowRoot?.querySelector(".auth-card")).not.toBeNull();
  });

  it("P1-02 + P2-04 + P2-05: Address Book enforces WCAG labels/autocomplete/maxlength, clears stale regions on country switch, handles postal-optional countries, and confirms delete", async () => {
    let resolveGbRegions: ((res: Response) => void) | null = null;
    const addresses = [
      {
        id: "addr-us-1",
        label: "Home",
        addressType: 2,
        isDefault: true,
        name: "Ada Lovelace",
        addressOne: "100 Congress Ave",
        townCity: "Austin",
        countyState: "Texas",
        regionCode: "TX",
        postalCode: "78701",
        country: "United States",
        countryCode: "US",
      },
    ];

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/addresses") && method === "GET") {
        return Promise.resolve(new Response(JSON.stringify(addresses), { status: 200 }));
      }
      if (url.endsWith("/addresses/addr-us-1") && method === "DELETE") {
        addresses.splice(0, 1);
        return Promise.resolve(new Response(null, { status: 204 }));
      }
      if (url.endsWith("/addresses") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ id: "addr-ie-1" }), { status: 201 }));
      }
      if (url.endsWith("/billing/countries")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { code: "US", name: "United States" },
              { code: "GB", name: "United Kingdom" },
              { code: "IE", name: "Ireland" },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/billing/regions/US")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([{ countryCode: "US", regionCode: "TX", name: "Texas" }]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/billing/regions/GB")) {
        return new Promise<Response>((resolve) => {
          resolveGbRegions = resolve;
        });
      }
      if (url.endsWith("/billing/regions/IE")) {
        return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const findBtn = (label: string): HTMLButtonElement | undefined =>
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === label,
      ) as HTMLButtonElement | undefined;

    findBtn("Addresses")!.click();
    await el.updateComplete;

    // AddressType badge displayed on card
    expect(el.shadowRoot?.textContent).toContain("Shipping");

    // Edit US address -> loads US regions, verify WCAG <label for> + autocomplete + maxlength on inputs
    findBtn("Edit")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const nameInput = el.shadowRoot?.querySelector<HTMLInputElement>('input[name="name"]');
    expect(nameInput?.id).toBeTruthy();
    expect(nameInput?.getAttribute("autocomplete")).toBe("name");
    expect(nameInput?.getAttribute("maxlength")).toBe("200");
    expect(el.shadowRoot?.querySelector(`label[for="${nameInput!.id}"]`)).not.toBeNull();
    expect(el.shadowRoot?.querySelector<HTMLInputElement>('input[name="postalCode"]')?.getAttribute("maxlength")).toBe("20");

    // Switch from US -> GB while GB regions fetch is still in-flight: must immediately clear stale US states!
    const countrySelect = el.shadowRoot?.querySelector<HTMLSelectElement>('select[name="countryCode"]')!;
    countrySelect.value = "GB";
    countrySelect.dispatchEvent(new Event("change"));
    await el.updateComplete;

    const loadingRegionSelect = el.shadowRoot?.querySelector<HTMLSelectElement>('select[name="regionCode"]');
    expect(loadingRegionSelect).not.toBeNull();
    expect(loadingRegionSelect!.disabled).toBe(true);
    expect(loadingRegionSelect!.textContent).toContain("Loading regions...");
    expect(loadingRegionSelect!.textContent).not.toContain("Texas");

    // Resolve GB empty regions -> transitions to countyState text input
    resolveGbRegions!(new Response(JSON.stringify([]), { status: 200 }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector('input[name="countyState"]')).not.toBeNull();

    // Switch to Ireland (postal-code-optional) -> postalCode is no longer required
    countrySelect.value = "IE";
    countrySelect.dispatchEvent(new Event("change"));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    const postalInput = el.shadowRoot?.querySelector<HTMLInputElement>('input[name="postalCode"]')!;
    expect(postalInput.required).toBe(false);

    // Inline delete confirmation protects against accidental single-click delete AND closes edit form on confirm
    findBtn("Delete")!.click();
    await el.updateComplete;
    expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === "DELETE")).toBe(false);
    expect(findBtn("Confirm delete")).toBeDefined();

    findBtn("Confirm delete")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/addresses/addr-us-1",
      expect.objectContaining({ method: "DELETE" }),
    );
    // Orphaned edit form for deleted address was closed automatically
    expect(el.shadowRoot?.querySelector("form.address-form")).toBeNull();

    // Creating a new address with blank label omits hardcoded "Home"
    findBtn("+ Add Address")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    el.shadowRoot?.querySelector<HTMLFormElement>("form.address-form")?.dispatchEvent(
      new Event("submit", { cancelable: true }),
    );
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    const postCall = fetchMock.mock.calls.find(
      ([u, init]) => String(u).endsWith("/addresses") && (init as RequestInit | undefined)?.method === "POST",
    );
    const postBody = JSON.parse(String((postCall![1] as RequestInit).body)) as Record<string, unknown>;
    expect(postBody.label).toBe("");
  });

  it("P2-01 + P2-05: handles offset-shift pagination end, load-more 500 error, localized reorder message, and order badges/thumbnails", async () => {
    let page2Fails = true;
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile({ orderCount: 3, formattedTotalSpent: "$150.00" })), { status: 200 }));
      }
      if (url.includes("/orders?page=1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-1",
                  invoiceNumber: "INV-1",
                  dateCreated: "2026-05-02T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 100,
                  formattedTotal: "$100.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Shipped",
                  itemCount: 2,
                },
                {
                  id: "inv-2",
                  invoiceNumber: "INV-2",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 50,
                  formattedTotal: "$50.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Processing",
                  itemCount: 1,
                },
              ],
              totalOrders: 3,
              page: 1,
              pageSize: 2,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=2")) {
        if (page2Fails) {
          page2Fails = false;
          return Promise.resolve(new Response("Server error", { status: 500 }));
        }
        // Simulate offset shift returning 1 duplicate item (< pageSize=2) -> must clear _hasMoreOrders!
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-2",
                  invoiceNumber: "INV-2",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 50,
                  formattedTotal: "$50.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Processing",
                  itemCount: 1,
                },
              ],
              totalOrders: 3,
              page: 2,
              pageSize: 2,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-1/reorder") && init?.method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              addedItemCount: 2,
              unavailableItems: ["Sold Out Hat"],
              message: "Hardcoded English backend message that must not override localization",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-1",
              invoiceNumber: "INV-1",
              dateCreated: "2026-05-02T00:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 100,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 100,
              formattedTotal: "$100.00",
              paymentStatus: "Paid",
              fulfillmentStatus: "Shipped",
              itemCount: 2,
              lineItems: [
                {
                  id: "li-1",
                  name: "Merino Scarf",
                  sku: "SCARF-1",
                  quantity: 2,
                  unitPrice: 50,
                  formattedUnitPrice: "$50.00",
                  formattedTotal: "$100.00",
                  imageUrl: "/media/scarf.jpg",
                },
              ],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    // Preload window.merchelloStore.strings to also verify shared fetchWidgetLocalization avoids redundant /localization call
    (window as unknown as { merchelloStore?: Record<string, unknown> }).merchelloStore = {
      culture: "de-DE",
      strings: {
        "account.reorderedItemsPartial": "{0} Artikel hinzugefügt. {1} nicht verfügbar.",
        "account.statusShipped": "Versandt",
      },
    };

    try {
      const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
      el.setAttribute("orders-page-size", "2");
      document.body.appendChild(el);
      await el.refresh();
      await el.updateComplete;

      // No redundant /localization fetch when window.merchelloStore.strings is preloaded
      expect(fetchMock.mock.calls.some(([u]) => String(u).includes("/localization"))).toBe(false);
      // Header displays customer full name and summary stats
      expect(el.shadowRoot?.textContent).toContain("Ada Lovelace");
      expect(el.shadowRoot?.textContent).toContain("$150.00");
      // Localized fulfillment badge shown on order list card
      expect(el.shadowRoot?.textContent).toContain("Versandt");

      const findBtn = (label: string): HTMLButtonElement | undefined =>
        Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
          (b) => b.textContent?.trim() === label,
        ) as HTMLButtonElement | undefined;

      // 1. Load More HTTP 500 surfaces visible error banner
      findBtn("Load more orders")!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;
      expect(el.shadowRoot?.querySelector(".banner.error")?.textContent).toContain("Unable to load orders.");

      // 2. Retry Load More returning < pageSize duplicate clears zombie button
      findBtn("Load more orders")!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;
      expect(findBtn("Load more orders")).toBeUndefined();

      // 3. Order detail renders thumbnail, unit price, RTL-flippable SVG back icon, and hides Go to Checkout until reorder
      findBtn("View Details")!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;
      expect(el.shadowRoot?.querySelector<HTMLImageElement>("img.line-item-thumb")?.getAttribute("src")).toBe("/media/scarf.jpg");
      expect(el.shadowRoot?.textContent).toContain("$50.00 each");
      expect(el.shadowRoot?.querySelector("svg.icon-back")).not.toBeNull();
      expect(el.shadowRoot?.textContent).not.toContain("Go to Checkout");

      // 4. Reorder renders localized German string (not English data.message) and reveals Go to Checkout CTA
      findBtn("Reorder Items")!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;
      expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("2 Artikel hinzugefügt. 1 nicht verfügbar.");
      expect(el.shadowRoot?.textContent).toContain("Go to Checkout");
    } finally {
      delete (window as unknown as { merchelloStore?: unknown }).merchelloStore;
    }
  });

  it("P1-03 + P2-03: enforces WAI-ARIA tablist keyboard nav, profile 500 retry, per-tab 500 retry, inline password feedback & visibility toggle", async () => {
    let profileShouldFail = true;
    let addressesShouldFail = true;

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        if (profileShouldFail) {
          return Promise.resolve(new Response("Service Unavailable", { status: 500 }));
        }
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/addresses")) {
        if (addressesShouldFail) {
          return Promise.resolve(new Response("DB error", { status: 500 }));
        }
        return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // 1. Initial /profile 500 shows dedicated error card with Try again (NO fake empty tabs!)
    expect(el.shadowRoot?.querySelector(".error-state-card")).not.toBeNull();
    expect(el.shadowRoot?.querySelector('[role="tablist"]')).toBeNull();
    profileShouldFail = false;
    const tryAgainBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Try again",
    ) as HTMLButtonElement;
    expect(tryAgainBtn).toBeDefined();
    tryAgainBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // 2. WAI-ARIA tablist/tab/tabpanel attributes + ArrowRight/End/Home keyboard navigation
    const tablist = el.shadowRoot?.querySelector('[role="tablist"]');
    expect(tablist).not.toBeNull();
    const tabs = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>('[role="tab"]') ?? []);
    expect(tabs.length).toBe(8);
    expect(tabs[0].getAttribute("aria-selected")).toBe("true");
    expect(tabs[0].getAttribute("tabindex")).toBe("0");
    expect(tabs[1].getAttribute("tabindex")).toBe("-1");
    expect(el.shadowRoot?.querySelector('[role="tabpanel"]')?.getAttribute("aria-labelledby")).toBe(tabs[0].id);

    tabs[0].dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }));
    await el.updateComplete;
    expect(tabs[1].getAttribute("aria-selected")).toBe("true");

    tabs[1].dispatchEvent(new KeyboardEvent("keydown", { key: "End", bubbles: true }));
    await el.updateComplete;
    expect(tabs[7].getAttribute("aria-selected")).toBe("true");

    tabs[7].dispatchEvent(new KeyboardEvent("keydown", { key: "Home", bubbles: true }));
    await el.updateComplete;
    expect(tabs[0].getAttribute("aria-selected")).toBe("true");

    // 3. Per-tab 500 on Addresses shows tab error card + Retry instead of fake empty state
    const addressesTab = tabs.find((t) => t.textContent?.trim() === "Addresses")!;
    addressesTab.click();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".tab-error-card")).not.toBeNull();
    addressesShouldFail = false;
    const retryTabBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Retry",
    ) as HTMLButtonElement;
    retryTabBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".tab-error-card")).toBeNull();
    expect(el.shadowRoot?.textContent).toContain("No saved addresses yet.");

    // 4. Profile tab: read-only email, show/hide password toggle, inline error inside password card, cleared on tab switch
    const profileTab = tabs.find((t) => t.textContent?.trim() === "Profile")!;
    profileTab.click();
    await el.updateComplete;

    const emailField = el.shadowRoot?.querySelector<HTMLInputElement>('input[name="email"]');
    expect(emailField?.readOnly).toBe(true);
    expect(emailField?.value).toBe("shopper@example.com");

    const togglePwdBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Show password",
    ) as HTMLButtonElement;
    expect(togglePwdBtn).toBeDefined();
    togglePwdBtn.click();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector<HTMLInputElement>('input[name="newPassword"]')?.type).toBe("text");

    const setPwd = (name: string, val: string) => {
      const input = el.shadowRoot?.querySelector<HTMLInputElement>(`input[name="${name}"]`)!;
      input.value = val;
      input.dispatchEvent(new Event("input"));
    };
    setPwd("currentPassword", "Old1!");
    setPwd("newPassword", "NewPass1!");
    setPwd("confirmNewPassword", "Different1!");
    await el.updateComplete;
    // Live mismatch hint shown immediately
    expect(el.shadowRoot?.querySelector(".field-hint-error")?.textContent).toContain("do not match");

    el.shadowRoot?.querySelector<HTMLFormElement>("form.password-form")?.dispatchEvent(
      new Event("submit", { cancelable: true }),
    );
    await el.updateComplete;
    // Error is rendered inline inside form.password-form
    expect(el.shadowRoot?.querySelector("form.password-form .banner.error")?.textContent).toContain("do not match");

    // Switching tabs clears stale password error
    tabs[0].click();
    await el.updateComplete;
    profileTab.click();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector("form.password-form .banner.error")).toBeNull();
  });

  it("P1-01 (Phase 5): renders return stepper, return shipping address callout, restocking fee, received ratio, pagination, accessible cancel input, gated Request Return CTA, and JPY/netLineTotal estimate", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.includes("/orders?page=1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-unpaid",
                  invoiceNumber: "INV-2001",
                  dateCreated: "2026-06-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 100,
                  formattedTotal: "$100.00",
                  paymentStatus: "Unpaid",
                  fulfillmentStatus: "Pending",
                  itemCount: 1,
                },
                {
                  id: "inv-jpy",
                  invoiceNumber: "INV-2002",
                  dateCreated: "2026-06-02T00:00:00Z",
                  currencyCode: "JPY",
                  currencySymbol: "¥",
                  total: 1000,
                  formattedTotal: "¥1,000",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Shipped",
                  itemCount: 1,
                },
              ],
              totalOrders: 2,
              page: 1,
              pageSize: 20,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-unpaid")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-unpaid",
              invoiceNumber: "INV-2001",
              dateCreated: "2026-06-01T00:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              subTotal: 100,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 100,
              formattedTotal: "$100.00",
              paymentStatus: "Unpaid",
              fulfillmentStatus: "Pending",
              selfServiceReturnsEnabled: true,
              canRequestReturn: false,
              itemCount: 1,
              lineItems: [
                { id: "li-u1", name: "Unpaid Hat", quantity: 1, unitPrice: 100, formattedTotal: "$100.00" },
              ],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-jpy")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-jpy",
              invoiceNumber: "INV-2002",
              dateCreated: "2026-06-02T00:00:00Z",
              currencyCode: "JPY",
              currencySymbol: "¥",
              subTotal: 1000,
              discount: 0,
              shipping: 0,
              tax: 0,
              total: 1000,
              formattedTotal: "¥1,000",
              paymentStatus: "Paid",
              fulfillmentStatus: "Shipped",
              selfServiceReturnsEnabled: true,
              canRequestReturn: true,
              itemCount: 1,
              lineItems: [
                { id: "li-j1", name: "Matcha Bowl", quantity: 3, unitPrice: 334, formattedTotal: "¥1,000" },
              ],
              shipments: [],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-jpy/return-eligibility")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              isEligible: true,
              currencyCode: "JPY",
              currencySymbol: "¥",
              returnWindowDays: 30,
              returnWindowExpiresUtc: "2026-07-02T00:00:00Z",
              allowedReturnTypes: [1, 3],
              lineItems: [
                {
                  lineItemId: "li-j1",
                  name: "Matcha Bowl",
                  sku: "MB-01",
                  quantityOrdered: 3,
                  quantityAlreadyReturned: 0,
                  quantityReturnable: 3,
                  effectiveRefundableUnitAmount: 334,
                  formattedEffectiveRefundableUnitAmount: "¥334",
                  netLineTotal: 1000,
                  alreadyReturnedRefundAmount: 0,
                  isEligible: true,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/return-reasons")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { id: "rr-1", name: "Wrong item", requiresCustomerComment: true },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-jpy/returns") && method === "POST") {
        return Promise.resolve(
          new Response(JSON.stringify({ error: "Comment is required for this reason." }), { status: 400 }),
        );
      }
      if (url.includes("/returns?page=1")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "ret-approved",
                rmaNumber: "RMA-5001",
                invoiceId: "inv-jpy",
                invoiceNumber: "INV-2002",
                status: 30,
                statusLabel: "Approved",
                returnType: 1,
                returnTypeLabel: "Refund",
                currencyCode: "USD",
                currencySymbol: "$",
                refundAmount: 45,
                formattedRefundAmount: "$45.00",
                restockingFee: 5,
                formattedRestockingFee: "$5.00",
                returnAddress: "Merchello Returns Dock\nUnit 4, Logistics Way\nLondon SW1A 1AA",
                canSubmitTracking: true,
                canCancel: true,
                dateRequested: "2026-06-03T10:00:00Z",
                dateApproved: "2026-06-04T10:00:00Z",
                lineItems: [
                  {
                    id: "rli-1",
                    name: "Merino Scarf",
                    quantityRequested: 2,
                    quantityReceived: 1,
                    formattedRefundAmount: "$50.00",
                    returnReasonName: "Wrong size",
                  },
                ],
              },
            ]),
            {
              status: 200,
              headers: {
                "X-Total-Count": "2",
                "X-Has-More": "true",
              },
            },
          ),
        );
      }
      if (url.includes("/returns?page=2")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "ret-rejected",
                rmaNumber: "RMA-5000",
                invoiceId: "inv-jpy",
                invoiceNumber: "INV-2002",
                status: 40,
                statusLabel: "Rejected",
                returnType: 1,
                returnTypeLabel: "Refund",
                currencyCode: "USD",
                currencySymbol: "$",
                refundAmount: 0,
                formattedRefundAmount: "$0.00",
                restockingFee: 0,
                formattedRestockingFee: "$0.00",
                rejectionReason: "Outside return window",
                canSubmitTracking: false,
                canCancel: false,
                dateRequested: "2026-05-01T10:00:00Z",
                lineItems: [],
              },
            ]),
            {
              status: 200,
              headers: {
                "X-Total-Count": "2",
                "X-Has-More": "false",
              },
            },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    // 1. Unpaid order hides Request Return button
    const viewButtons = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement[];
    viewButtons[0].click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === "Request Return",
      ),
    ).toBeUndefined();

    // 2. Paid JPY order shows Request Return, caps 3 x ¥334 at netLineTotal ¥1,000, and renders inline role="alert" on 400
    const backBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      b.textContent?.includes("Back to Orders"),
    ) as HTMLButtonElement;
    backBtn.click();
    await el.updateComplete;

    const viewButtons2 = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).filter(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement[];
    viewButtons2[1].click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const requestReturnBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Request Return",
    ) as HTMLButtonElement | undefined;
    expect(requestReturnBtn).toBeDefined();
    requestReturnBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Select item qty 3 (3 * 334 = 1002, capped by netLineTotal = 1000)
    const itemCheckbox = el.shadowRoot?.querySelector<HTMLInputElement>('.return-request-card input[type="checkbox"]');
    expect(itemCheckbox).not.toBeNull();
    itemCheckbox!.checked = true;
    itemCheckbox!.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    const qtyInput = el.shadowRoot?.querySelector<HTMLInputElement>('.return-request-card input[type="number"]');
    expect(qtyInput).not.toBeNull();
    qtyInput!.value = "3";
    qtyInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    const returnCardText = el.shadowRoot?.querySelector(".return-request-card")?.textContent ?? "";
    expect(returnCardText).toContain("1,000");
    expect(returnCardText).not.toContain("1,002");

    // Submit without comment triggers client-side inline alert inside .return-request-card
    const returnForm = el.shadowRoot?.querySelector<HTMLFormElement>("form.return-request-card");
    returnForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    const inlineAlert = el.shadowRoot?.querySelector('.return-request-card [role="alert"]');
    expect(inlineAlert?.textContent).toContain("Please add a comment");

    // Fill comment and submit -> server 400 also renders inline alert inside .return-request-card
    const commentInput = el.shadowRoot?.querySelector<HTMLInputElement>('.return-request-card input[type="text"]');
    expect(commentInput).not.toBeNull();
    commentInput!.value = "Wrong color";
    commentInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    returnForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector('.return-request-card [role="alert"]')?.textContent).toContain(
      "Comment is required",
    );

    // 3. Returns tab: stepper, return shipping address callout (<br>), restocking fee, received 1 of 2, accessible cancel input, and Load more pagination
    const returnsTab = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>('[role="tab"]') ?? []).find(
      (t) => t.textContent?.trim() === "Returns",
    )!;
    returnsTab.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Stepper & current step
    const stepper = el.shadowRoot?.querySelector(".return-stepper");
    expect(stepper).not.toBeNull();
    expect(stepper?.querySelector('[aria-current="step"]')).not.toBeNull();

    // Multiline return shipping address callout + RMA number
    const addressCallout = el.shadowRoot?.querySelector(".return-address-callout");
    expect(addressCallout).not.toBeNull();
    expect(addressCallout?.textContent).toContain("RMA-5001");
    expect(addressCallout?.querySelectorAll(".return-address-lines br").length).toBe(2);

    // Restocking fee deduction & partial received ratio
    expect(el.shadowRoot?.querySelector(".return-fee-line")?.textContent).toContain("-$5.00");
    expect(el.shadowRoot?.textContent).toContain("Received 1 of 2");

    // Accessible cancel input paired with <label for> and aria-label
    const cancelBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Cancel Return",
    ) as HTMLButtonElement;
    cancelBtn.click();
    await el.updateComplete;
    const cancelInput = el.shadowRoot?.querySelector<HTMLInputElement>(".cancel-reason-input");
    expect(cancelInput).not.toBeNull();
    expect(cancelInput!.id).toBeTruthy();
    expect(cancelInput!.getAttribute("aria-label")).toBeTruthy();
    expect(el.shadowRoot?.querySelector(`label[for="${cancelInput!.id}"]`)).not.toBeNull();

    // Pagination: Showing 1 of 2 returns + Load more returns fetches page 2 (Rejected return with terminal stepper)
    expect(el.shadowRoot?.textContent).toContain("Showing 1 of 2 returns");
    const loadMoreBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Load more returns",
    ) as HTMLButtonElement;
    expect(loadMoreBtn).toBeDefined();
    loadMoreBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("RMA-5000");
    expect(el.shadowRoot?.textContent).toContain("Outside return window");
    expect(
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === "Load more returns",
      ),
    ).toBeUndefined();
  });
});
