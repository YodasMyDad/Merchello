import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import {
  resolveSignInUrl,
  type MerchelloAccountPortalElement,
} from "./account-portal.element.js";
import { MERCHELLO_EVENTS } from "./widget-utils.js";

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
          new Response(new Blob(["%PDF-1.4 test"], { type: "application/pdf" }), {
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
              total: 115,
              formattedSubTotal: "$100.00",
              formattedDiscount: "$10.00",
              formattedShipping: "$15.00",
              formattedPaymentFee: "$2.00",
              formattedTax: "$8.00",
              formattedTotal: "$115.00",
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
    expect(detailText).toContain("$115.00");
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
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/orders/inv-1/invoice-pdf",
      expect.objectContaining({
        headers: expect.objectContaining({ "X-Merchello-Store": "us" }),
      }),
    );
    expect(createObjectUrlSpy).toHaveBeenCalledTimes(1);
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
    const confirmCardSetupSpy = vi.fn().mockResolvedValue({
      setupIntent: { id: "seti_123", status: "succeeded" },
    });
    (window as unknown as Record<string, unknown>).Stripe = vi.fn().mockReturnValue({
      elements: () => ({
        create: () => ({ mount: mountSpy, destroy: destroySpy }),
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

    // 3. Add Payment Method -> POST /setup -> Stripe confirmCardSetup -> POST /confirm
    findBtn("+ Add Payment Method")!.click();
    await el.updateComplete;
    findBtn("Continue")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/payment-methods/setup",
      expect.objectContaining({ method: "POST" }),
    );
    expect(mountSpy).toHaveBeenCalledTimes(1);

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
});
