/** Signing in brings back the basket the member left, and the page shows the addresses in it. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { AddressDto, CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

const home: AddressDto = {
  name: "Ann Buyer", company: "", addressOne: "1 High Street", addressTwo: "", townCity: "Leeds", countyState: "", regionCode: "",
  postalCode: "LS1 1AA", country: "United Kingdom", countryCode: "GB", phone: "01130000000",
};
const paris: AddressDto = { ...home, addressOne: "5 Rue Haute", townCity: "Paris", postalCode: "75001", country: "France", countryCode: "FR" };
const office: AddressDto = { ...home, name: "Ann Office", addressOne: "9 Office Road", townCity: "York", postalCode: "YO1 1AA" };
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
    requiresShipping: true, isDigitalOnly: false, hasDigitalProducts: false, defaultCountryCode: "GB", shippingGroups,
    selectedShippingOptions: { g1: "so:o1" }, selectedDeliveryDates: {}, currencyDecimalPlaces: 2, paymentMethods: [], savedPaymentMethods: [],
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...changes,
  }) as unknown as CheckoutStateDto;

describe("the addresses after signing in", () => {
  let api: CheckoutApiClient;
  let engine: CheckoutEngine;
  let calls: string[];

  function open(guest: Partial<CheckoutStateDto>, member: Partial<CheckoutStateDto>): void {
    const countries = [{ code: "GB", name: "United Kingdom" }, { code: "FR", name: "France" }];
    vi.spyOn(api, "getState").mockResolvedValue(createState({ isLoggedIn: true, memberEmail: "ann@example.com", ...member }));
    engine = new CheckoutEngine(
      {
        state: createState(guest), shippingCountries: countries, billingCountries: countries,
        orderTerms: { showCheckbox: false }, storeName: "Shop", culture: "en", strings: {},
      } as unknown as CheckoutInitialPayload,
      api,
      new PaymentHost(),
    );
    engine.setEmail("ann@example.com");
    engine.setSignInPassword("secret");
  }

  beforeEach(() => {
    calls = [];
    api = new CheckoutApiClient();
    vi.spyOn(api, "signIn").mockResolvedValue({ success: true });
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "getAppliedGiftCards").mockRejectedValue(new Error("not needed"));
    vi.spyOn(api, "getSavedAddresses").mockResolvedValue([
      { id: "default", addressType: "3", isDefault: true, ...office },
    ] as never);
    vi.spyOn(api, "captureAddress").mockImplementation(async (sent) => {
      calls.push(`save ${sent.shippingAddress.addressOne} ${sent.shippingSameAsBilling}`);
      return { success: true } as never;
    });
    vi.spyOn(api, "initialize").mockImplementation(async (sent) => {
      calls.push(`quote ${sent.countryCode} ${sent.postalCode}`);
      return { success: true, basket: createState().basket, shippingGroups };
    });
  });

  afterEach(() => {
    engine.dispose();
    vi.restoreAllMocks();
  });

  it("shows the address the member left, and quotes for its country", async () => {
    open({}, { shippingAddress: paris, billingAddress: paris });

    await engine.signIn();
    await vi.waitFor(() => expect(engine.state.savedAddresses).toHaveLength(1));

    expect(engine.state.shippingAddress).toMatchObject({ addressOne: "5 Rue Haute", townCity: "Paris", countryCode: "FR" });
    expect(engine.state.billingSameAsShipping).toBe(true);
    // Not for the country of the empty form, which would be saved in the member's address
    expect(calls).toEqual(["quote FR 75001", "save 5 Rue Haute true"]);
  });

  it("keeps another billing address, with the box unticked", async () => {
    open({}, { shippingAddress: home, billingAddress: office, shippingSameAsBilling: false });

    await engine.signIn();

    expect(engine.state.shippingAddress.addressOne).toBe("1 High Street");
    expect(engine.state.billingAddress.addressOne).toBe("9 Office Road");
    expect(engine.state.billingSameAsShipping).toBe(false);
  });

  it("opens the card form, which waits for a complete address", async () => {
    const card = { providerAlias: "stripe", methodAlias: "cards", displayName: "Card", integrationType: IntegrationType.HostedFields, isExpressCheckout: false };
    const paymentMethods = [card] as unknown as CheckoutStateDto["paymentMethods"];
    open({ paymentMethods }, { paymentMethods, shippingAddress: home, billingAddress: onlyCountry });
    const opened = vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(true as never);
    await engine.selectPaymentMethod(engine.state.paymentMethods[0]);
    expect(engine.canInitializePaymentForm()).toBe(false);
    opened.mockClear();

    await engine.signIn();
    engine.setAcceptedTerms(true);

    expect(engine.canInitializePaymentForm()).toBe(true);
    await vi.waitFor(() => expect(opened).toHaveBeenCalled());
  });

  it("keeps the address that the shopper typed before signing in", async () => {
    open({}, { shippingAddress: home, billingAddress: home });
    for (const field of ["name", "addressOne", "townCity", "postalCode"] as const) {
      engine.updateAddressField("shipping", field, office[field] as string);
    }
    await engine.captureCurrentAddresses(); // In the guest's basket, which is gone after signing in
    calls.length = 0;

    await engine.signIn();

    expect(engine.state.shippingAddress.addressOne).toBe("9 Office Road");
    expect(calls[0]).toBe("save 9 Office Road true");
    expect(calls).toContain("quote GB YO1 1AA");
  });

  it("leaves the form as it is when the member has no address", async () => {
    open({}, {});
    vi.mocked(api.getSavedAddresses).mockResolvedValue([]);
    engine.updateAddressField("shipping", "name", "Ann");

    await engine.signIn();

    expect(engine.state.shippingAddress).toMatchObject({ name: "Ann", addressOne: "", countryCode: "GB" });
    expect(engine.state.billingSameAsShipping).toBe(true);
  });

  it("does not show the address of a pickup location as the member's own", async () => {
    open({}, { shippingAddress: office, billingAddress: home, shippingSameAsBilling: false, fulfillmentMode: "pickup" });
    vi.mocked(api.getSavedAddresses).mockResolvedValue([]);

    await engine.signIn();

    expect(engine.state.shippingAddress.addressOne).toBe("");
  });

  it.each([true, false])("follows the member's box (%s) when a basket without delivery gets a product to deliver", async (isTicked) => {
    open(
      { requiresShipping: false, isDigitalOnly: true, hasDigitalProducts: true },
      { shippingAddress: home, billingAddress: isTicked ? home : office, shippingSameAsBilling: isTicked },
    );
    expect(engine.state.billingSameAsShipping).toBe(false); // There is no delivery address to use

    await engine.signIn();

    expect(engine.state.requiresShipping).toBe(true);
    expect(engine.state.billingSameAsShipping).toBe(isTicked);
    expect(engine.state.shippingAddress.addressOne).toBe("1 High Street");
  });
});
