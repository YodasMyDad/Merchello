/** Which details the page sends and shows: the shopper's own, and never more than they said. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient, type SaveAddressesPayload } from "./api/checkout-api.js";
import "./components/merchello-checkout.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { AddressDto, CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

const home: AddressDto = {
  name: "Ann Buyer", company: "", addressOne: "1 High Street", addressTwo: "", townCity: "Leeds", countyState: "", regionCode: "",
  postalCode: "LS1 1AA", country: "United Kingdom", countryCode: "GB", phone: "01130000000",
};
const strangers: AddressDto = { ...home, name: "Bob Before", addressOne: "13 Secret Street", townCity: "York", postalCode: "YO1 1AA" };
const onlyCountry = { countryCode: "GB" } as AddressDto;
const shippingGroups = [
  { groupId: "g1", groupName: "Main", lineItems: [], shippingOptions: [{ id: "o1", name: "Standard", selectionKey: "so:o1", cost: 5 }] },
] as unknown as CheckoutStateDto["shippingGroups"];

const createState = (changes: Partial<CheckoutStateDto> = {}): CheckoutStateDto =>
  ({
    stateVersion: "v1",
    basket: {
      id: "basket", lineItems: [{ id: "li", sku: "S", name: "Stand", productRootName: "Stand", selectedOptions: [], quantity: 1, lineItemType: 0 }],
      total: 10, displayTotal: 10, currency: "GBP", displayCurrencyCode: "GBP", appliedDiscounts: [], errors: [],
    },
    billingAddress: onlyCountry, shippingAddress: onlyCountry, shippingSameAsBilling: true, email: "", isLoggedIn: false,
    acceptsMarketing: false, customerNote: null, deliveryInstructions: null, isGift: false, giftMessage: null,
    showOrderNotes: true, showDeliveryInstructions: true, showGiftOptions: true,
    requiresShipping: true, isDigitalOnly: false, hasDigitalProducts: false, defaultCountryCode: "GB", shippingGroups,
    selectedShippingOptions: { g1: "so:o1" }, selectedDeliveryDates: {}, currencyDecimalPlaces: 2, paymentMethods: [], savedPaymentMethods: [],
    upsells: { inline: [], interstitial: [], orderBump: [] },
    fulfillmentMode: "ship", hasPickupLocations: false, pickupLocations: [],
    ...changes,
  }) as unknown as CheckoutStateDto;

describe("the details of the shopper", () => {
  let api: CheckoutApiClient;
  let engine: CheckoutEngine;
  let sent: SaveAddressesPayload[];

  function open(page: Partial<CheckoutStateDto>, later: Partial<CheckoutStateDto> = page): void {
    const countries = [{ code: "GB", name: "United Kingdom" }];
    vi.spyOn(api, "getState").mockImplementation(async () => createState(later));
    engine = new CheckoutEngine(
      {
        state: createState(page), shippingCountries: countries, billingCountries: countries,
        orderTerms: { showCheckbox: false }, storeName: "Shop", culture: "en", strings: {},
      } as unknown as CheckoutInitialPayload,
      api,
      new PaymentHost(),
    );
  }

  async function signIn(email = "ann@example.com"): Promise<void> {
    engine.setEmail(email);
    engine.setSignInPassword("secret");
    await engine.signIn();
  }

  const typeStreet = (street: string): void => engine.updateAddressField("shipping", "addressOne", street);

  beforeEach(() => {
    sent = [];
    api = new CheckoutApiClient();
    vi.spyOn(api, "signIn").mockResolvedValue({ success: true });
    vi.spyOn(api, "signOut").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "getAppliedGiftCards").mockRejectedValue(new Error("not needed"));
    vi.spyOn(api, "getSavedAddresses").mockResolvedValue([]);
    vi.spyOn(api, "saveOrderNotes").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureAddress").mockImplementation(async (payload) => {
      sent.push(payload);
      return { success: true } as never;
    });
    vi.spyOn(api, "initialize").mockResolvedValue({ success: true, basket: createState().basket, shippingGroups });
  });

  afterEach(() => {
    engine.dispose();
    document.body.innerHTML = "";
    vi.restoreAllMocks();
  });

  describe("news and offers", () => {
    it("is no choice when the shopper did not touch the box", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com" });
      typeStreet("2 High Street");

      await engine.captureCurrentAddresses();

      expect(sent[0]).toMatchObject({ acceptsMarketing: false, hasExplicitMarketingPreference: false });
    });

    it.each([true, false])("is a choice when the shopper changed the box to %s", async (isTicked) => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com", acceptsMarketing: !isTicked });

      engine.setAcceptsMarketing(isTicked);
      await vi.waitFor(() => expect(sent).toHaveLength(1));

      expect(sent[0]).toMatchObject({ acceptsMarketing: isTicked, hasExplicitMarketingPreference: true });
    });

    it("is a choice when the box was ticked and the shopper left it", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com", acceptsMarketing: true });
      typeStreet("2 High Street");

      await engine.captureCurrentAddresses();

      expect(sent[0]).toMatchObject({ acceptsMarketing: true, hasExplicitMarketingPreference: true });
    });

    it.each([
      ["billing only", { requiresShipping: false, isDigitalOnly: true, billingAddress: home }],
      ["pickup", { fulfillmentMode: "pickup" as const, hasPickupLocations: true, billingAddress: home }],
    ])("is sent with every kind of order: %s", async (_, page) => {
      open({ email: "ann@example.com", ...page });

      await engine.captureCurrentAddresses();

      expect(sent[0]).toMatchObject({ hasExplicitMarketingPreference: false });
    });

    it("does not save the address again because of the box alone", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com" });
      typeStreet("2 High Street");
      await engine.captureCurrentAddresses();
      engine.setAcceptsMarketing(true);
      await vi.waitFor(() => expect(sent).toHaveLength(2));

      await engine.captureCurrentAddresses();

      expect(sent).toHaveLength(2);
    });

    it("shows the subscription of the customer who signs in", async () => {
      open({}, { isLoggedIn: true, memberEmail: "ann@example.com", acceptsMarketing: true });

      await signIn();

      expect(engine.state.acceptsMarketing).toBe(true);
    });

    it("keeps what the shopper chose before signing in", async () => {
      open({ acceptsMarketing: true }, { isLoggedIn: true, memberEmail: "ann@example.com", acceptsMarketing: true });
      engine.setAcceptsMarketing(false);

      await signIn();

      expect(engine.state.acceptsMarketing).toBe(false);
    });
  });

  /** The customer goes on in another browser, and both show the basket that is the newest. */
  describe("a page that gets another basket", () => {
    const other = { ...createState().basket, id: "other basket" };

    async function getOtherBasket(): Promise<void> {
      await engine.captureCurrentAddresses();
      await engine.flushOrderNotes();
      sent = [];
      vi.mocked(api.saveOrderNotes).mockClear();
      vi.mocked(api.initialize).mockResolvedValue({ success: true, basket: other, shippingGroups });
      await engine.recalculateShipping();
    }

    it("saves the address that it shows in that one too", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com" });
      await getOtherBasket();

      expect(await engine.captureCurrentAddresses()).toBe(true);

      expect(sent).toHaveLength(1);
      expect(sent[0].shippingAddress).toMatchObject({ addressOne: "1 High Street" });
      await engine.captureCurrentAddresses();
      expect(sent).toHaveLength(1);
    });

    it("saves the notes that it shows in that one too", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com", customerNote: "Ring twice" });
      await getOtherBasket();

      await engine.flushOrderNotes();

      expect(api.saveOrderNotes).toHaveBeenCalledWith(expect.objectContaining({ customerNote: "Ring twice" }));
    });

    it("has nothing to save without notes", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com" });
      await getOtherBasket();

      await engine.flushOrderNotes();

      expect(api.saveOrderNotes).not.toHaveBeenCalled();
    });
  });

  it("shows the note in the customer's own basket after signing in, not the one on the page", async () => {
    const own = { ...createState().basket, id: "own basket" };
    open(
      { shippingAddress: home, billingAddress: home, customerNote: "Typed as a guest" },
      { isLoggedIn: true, memberEmail: "ann@example.com", basket: own, shippingAddress: home, billingAddress: home, customerNote: "Own note" },
    );
    vi.mocked(api.initialize).mockResolvedValue({ success: true, basket: own, shippingGroups });

    await signIn();

    expect(engine.state.customerNote).toBe("Own note");
    expect(api.saveOrderNotes).not.toHaveBeenCalled();
  });

  describe("signing in on a shared computer", () => {
    const leftBySomebodyElse: Partial<CheckoutStateDto> = {
      email: "bob@example.com", shippingAddress: strangers, billingAddress: strangers, customerNote: "Bob's note",
      deliveryInstructions: "Behind Bob's shed", isGift: true, giftMessage: "From Bob",
    };
    const member: Partial<CheckoutStateDto> = { isLoggedIn: true, memberEmail: "ann@example.com" };
    const removedByServer = (): void => void vi.mocked(api.signIn).mockResolvedValue({ success: true, areDetailsRemoved: true });
    const isTypedHere = (): boolean | undefined => vi.mocked(api.signIn).mock.calls[0][0].areDetailsTypedHere;

    it.each([
      ["countryCode", "FR", false],
      ["regionCode", "IDF", false],
      ["postalCode", "75001", false],
      ["name", "Ann Buyer", true],
      ["phone", "0190", true],
    ] as const)("tells whether the shopper typed who or where they are: %s", async (field, value, isTold) => {
      open(leftBySomebodyElse, member);
      engine.updateAddressField("shipping", field, value);

      await signIn();

      expect(isTypedHere()).toBe(isTold);
    });

    it("counts an address chosen from the suggestions as typed", async () => {
      open(leftBySomebodyElse, member);
      vi.spyOn(api, "resolveAddressLookup").mockResolvedValue({ success: true, address: home } as never);

      await engine.selectAddressSuggestion("shipping", "suggestion");
      await signIn();

      expect(isTypedHere()).toBe(true);
    });

    it("takes away what somebody else typed, and does not save it for the customer", async () => {
      open(leftBySomebodyElse, member);
      removedByServer();

      await signIn();

      expect(isTypedHere()).toBe(false);
      expect(engine.state.shippingAddress).toMatchObject({ name: "", addressOne: "", townCity: "", postalCode: "", phone: "", countryCode: "GB" });
      expect(engine.state.billingAddress).toMatchObject({ name: "", addressOne: "" });
      expect(engine.state.billingSameAsShipping).toBe(true);
      expect(engine.state).toMatchObject({ customerNote: "", deliveryInstructions: "", isGift: false, giftMessage: "" });
      expect(JSON.stringify(sent)).not.toContain("13 Secret Street");
      expect(JSON.stringify(vi.mocked(api.initialize).mock.calls)).not.toContain("YO1 1AA");
    });

    it("shows the customer's own address instead", async () => {
      open(leftBySomebodyElse, { ...member, shippingAddress: home, billingAddress: home, customerNote: "Ann's note" });
      removedByServer();

      await signIn();

      expect(engine.state.shippingAddress.addressOne).toBe("1 High Street");
      expect(engine.state.customerNote).toBe("Ann's note");
      expect(JSON.stringify(sent)).not.toContain("13 Secret Street");
    });

    it("fills in the customer's default address", async () => {
      open(leftBySomebodyElse, member);
      removedByServer();
      vi.mocked(api.getSavedAddresses).mockResolvedValue([{ id: "default", addressType: "3", isDefault: true, ...home }] as never);

      await signIn();

      await vi.waitFor(() => expect(engine.state.shippingAddress.addressOne).toBe("1 High Street"));
    });

    it("keeps the address that the server left in the basket", async () => {
      open({ email: "Ann@Example.com", shippingAddress: home, billingAddress: home }, member);

      await signIn();

      expect(engine.state.shippingAddress.addressOne).toBe("1 High Street");
      expect(sent[0].shippingAddress.addressOne).toBe("1 High Street");
    });

    it("keeps the address when the shopper changed it here", async () => {
      open(leftBySomebodyElse, member);
      typeStreet("5 New Road");

      await signIn();

      expect(isTypedHere()).toBe(true);
      expect(engine.state.shippingAddress.addressOne).toBe("5 New Road");
      expect(sent[0].shippingAddress.addressOne).toBe("5 New Road");
    });

    it("says that everything is the shopper's own when the page opened empty", async () => {
      open({}, member);
      engine.setEmail("anm@example.com");
      engine.setCustomerNote("My note");

      await signIn();

      expect(isTypedHere()).toBe(true);
    });

    it.each([
      ["email address", { email: "bob@example.com" }],
      ["note", { customerNote: "Bob's note" }],
      ["billing address", { billingAddress: strangers }],
    ])("lets the server decide when the page opened with an earlier %s", async (_, page) => {
      open(page, member);

      await signIn();

      expect(isTypedHere()).toBe(false);
    });

    it("starts again after signing out", async () => {
      open({ isLoggedIn: true, memberEmail: "ann@example.com", shippingAddress: home, billingAddress: home, customerNote: "Ann's note" }, {});
      typeStreet("5 New Road");
      engine.setCustomerNote("Ann's other note");

      await engine.signOut();

      expect(engine.state.shippingAddress.addressOne).toBe("");
      expect(engine.state.customerNote).toBe("");
      await engine.flushOrderNotes();
      expect(api.saveOrderNotes).not.toHaveBeenCalled();
    });
  });

  describe("notes", () => {
    it("keeps a note that is not saved yet when the page asks for the order again", async () => {
      open({ customerNote: "Old" });
      engine.setCustomerNote("New");

      await engine.refreshStateFromServer();

      expect(engine.state.customerNote).toBe("New");
    });

    it("keeps a note that is saved while the page asks for the order again", async () => {
      open({ customerNote: "Old" });
      let answer: (state: CheckoutStateDto) => void = () => {};
      vi.mocked(api.getState).mockImplementation(() => new Promise((resolve) => (answer = resolve)));

      const refresh = engine.refreshStateFromServer();
      engine.setCustomerNote("New");
      await engine.flushOrderNotes();
      answer(createState({ customerNote: "Old" })); // Read before the note was saved
      await refresh;

      expect(engine.state.customerNote).toBe("New");
    });

    it("saves the delivery instructions again after pickup and back", async () => {
      open({ shippingAddress: home, billingAddress: home, email: "ann@example.com", deliveryInstructions: "Under the mat", hasPickupLocations: true });
      vi.spyOn(api, "setFulfillmentMode").mockImplementation(async ({ fulfillmentMode }) =>
        ({ success: true, basket: createState().basket, shippingGroups, fulfillmentMode, hasPickupLocations: true, pickupLocations: [] }) as never);

      await engine.setFulfillmentMode("pickup");
      await engine.setFulfillmentMode("ship");
      await engine.flushOrderNotes();

      expect(engine.state.deliveryInstructions).toBe("Under the mat");
      // The server forgets them when the order is collected
      expect(api.saveOrderNotes).toHaveBeenLastCalledWith(expect.objectContaining({ deliveryInstructions: "Under the mat" }));
    });
  });

  it("lets the shopper choose delivery when the pickup location has closed", async () => {
    open({ fulfillmentMode: "pickup", hasPickupLocations: false, pickupLocations: [], billingAddress: home });
    const page = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    page.engine = engine;
    document.body.appendChild(page);
    await page.updateComplete;

    expect(page.querySelector<HTMLInputElement>("#checkout-fulfillment-ship")).not.toBeNull();
    expect(page.querySelector<HTMLInputElement>("#checkout-fulfillment-pickup")?.checked).toBe(true);
  });
});
