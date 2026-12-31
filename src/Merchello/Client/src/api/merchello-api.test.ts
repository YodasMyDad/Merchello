import { beforeEach, describe, expect, it, vi } from "vitest";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { ChangedSinceLoadedError } from "@shared/types/changed-since-loaded-error.js";
import { isApiAuthReady, MerchelloApi, setApiConfig } from "@api/merchello-api.js";
import { StockConflictError } from "@products/types/stock-conflict-error.js";
import { RenewalPriceChangeError } from "@subscriptions/types/renewal-price-change-error.js";

interface MockResponseOptions {
  ok?: boolean;
  status?: number;
  statusText?: string;
  contentType?: string | null;
  jsonData?: unknown;
  textData?: string;
}

function createMockResponse(options: MockResponseOptions = {}): Response {
  const {
    ok = true,
    status = 200,
    statusText = "OK",
    contentType = "application/json",
    jsonData = {},
    textData = typeof jsonData === "string" ? jsonData : JSON.stringify(jsonData),
  } = options;

  return {
    ok,
    status,
    statusText,
    headers: {
      get: (name: string) => (name.toLowerCase() === "content-type" ? contentType : null),
    } as Headers,
    json: vi.fn().mockResolvedValue(jsonData),
    text: vi.fn().mockResolvedValue(textData),
  } as unknown as Response;
}

describe("merchello api client", () => {
  let fetchMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    setApiConfig({
      token: undefined,
      baseUrl: "",
      credentials: "same-origin",
    });
  });

  it("keeps the new renewal total of a refused address, and sends the confirmed one", async () => {
    const priceChange = { error: "Each renewal would cost more.", newRenewalTotal: 19, formattedNewRenewalTotal: "£19.00" };
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ ok: false, status: 409, jsonData: priceChange }))
      .mockResolvedValueOnce(createMockResponse({ ok: false, status: 409, jsonData: { error: "Changed by someone else." } }));

    const { error } = await MerchelloApi.updateSubscriptionShippingAddress("s", { countryCode: "FR" });
    expect(error).toBeInstanceOf(RenewalPriceChangeError);
    expect((error as RenewalPriceChangeError).priceChange).toEqual(priceChange);

    const { error: other } = await MerchelloApi.updateSubscriptionShippingAddress("s", { countryCode: "FR" }, 19);
    expect(other).not.toBeInstanceOf(RenewalPriceChangeError);
    expect(JSON.parse(String((fetchMock.mock.calls[1]![1] as RequestInit).body))).toEqual({
      shippingAddress: { countryCode: "FR" },
      confirmedRenewalTotal: 19,
    });
  });

  it("sends the known renewal total with a quantity, and keeps the new one of the answer", async () => {
    const priceChange = { error: "Each renewal would cost more.", newRenewalTotal: 34 };
    fetchMock.mockResolvedValueOnce(createMockResponse({ ok: false, status: 409, jsonData: priceChange }));

    const { error } = await MerchelloApi.updateSubscriptionQuantity("s", 3, 14);

    expect((error as RenewalPriceChangeError).priceChange).toEqual(priceChange);
    expect(JSON.parse(String((fetchMock.mock.calls[0]![1] as RequestInit).body))).toEqual({
      quantity: 3,
      confirmedRenewalTotal: 14,
    });
  });

  it("sends a searched gift card code in the body and not in the URL", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse());

    await MerchelloApi.getGiftCards({ search: "GC-ABCDEFGH2345", page: 1 });

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toMatch(/\/gift-cards\/search$/);
    expect(init.method).toBe("POST");
    expect(JSON.parse(init.body as string)).toEqual({ search: "GC-ABCDEFGH2345", page: 1 });
  });

  it("keeps the stock conflicts of a refused variant save, and none when the response has none", async () => {
    const stockConflicts = [{ variantId: "v", warehouseId: "w", expectedStock: 10, liveStock: 6 }];
    const refusal = (jsonData: unknown): Response =>
      createMockResponse({ ok: false, status: 400, statusText: "Bad Request", jsonData });
    fetchMock
      .mockResolvedValueOnce(refusal({ errors: ["Stock changed", "Stock changed"], stockConflicts }))
      .mockResolvedValueOnce(refusal({ errors: ["Stock changed"] }));

    const { error } = await MerchelloApi.updateVariant("p", "v", { sku: "A" });
    expect(error).toBeInstanceOf(StockConflictError);
    expect(error?.message).toBe("Stock changed; Stock changed");
    expect((error as StockConflictError).stockConflicts).toEqual(stockConflicts);

    const { error: older } = await MerchelloApi.updateVariant("p", "v", { sku: "A" });
    expect(older).not.toBeInstanceOf(StockConflictError);
    expect(older?.message).toBe("Stock changed");
  });

  it("uses GET with default base url and parses json responses", async () => {
    const settings = {
      currencyCode: "GBP",
      currencySymbol: "£",
      invoiceNumberPrefix: "INV-",
      lowStockThreshold: 10,
      discountCodeLength: 8,
      defaultDiscountPriority: 1000,
      defaultPaginationPageSize: 50,
      refundQuickAmountPercentages: [50],
    };

    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: settings }));

    const result = await MerchelloApi.getSettings();

    expect(result.error).toBeUndefined();
    expect(result.data).toEqual(settings);
    expect(fetchMock).toHaveBeenCalledWith(
      "/umbraco/api/v1/settings",
      expect.objectContaining({
        method: "GET",
        credentials: "same-origin",
        headers: expect.objectContaining({
          "Content-Type": "application/json",
        }),
      })
    );
  });

  it("calls store-configuration GET endpoint with expected path", async () => {
    const configuration = {
      storeKey: "default",
      store: {
        invoiceNumberPrefix: "INV-",
        name: "Acme Store",
        email: null,
        phone: null,
        websiteUrl: null,
        address: "123 Commerce Street\nNew York, NY 10001\nUnited States",
        logoMediaKey: null,
        logoUrl: null,
        displayPricesIncTax: true,
        showStockLevels: true,
        lowStockThreshold: 5,
        storeCurrencyCode: "USD",
        defaultShippingCountry: "US",
        isCurrencyLocked: false,
        storeMode: "simple" as const,
        defaultWarehouseId: null,
        setupCompleted: true,
      },
      invoiceReminders: {
        reminderDaysBeforeDue: 7,
        overdueReminderIntervalDays: 7,
        maxOverdueReminders: 3,
        checkIntervalHours: 24,
      },
      policies: {
        termsContent: null,
        privacyContent: null,
      },
      checkout: {
        headerBackgroundImageMediaKey: null,
        headerBackgroundImageUrl: null,
        headerBackgroundColor: null,
        logoPosition: "Left",
        logoMaxWidth: 200,
        primaryColor: "#000000",
        accentColor: "#0066FF",
        backgroundColor: "#FFFFFF",
        textColor: "#333333",
        errorColor: "#DC2626",
        headingFontFamily: "system-ui",
        bodyFontFamily: "system-ui",
        billingPhoneRequired: true,
        confirmationRedirectUrl: null,
        customScriptUrl: "/js/checkout-analytics.js",
        orderTerms: {
          showCheckbox: true,
          checkboxText: "I agree to terms",
          checkboxRequired: true,
        },
      },
      abandonedCheckout: {
        enabled: true,
        abandonmentThresholdHours: 1,
        recoveryExpiryDays: 30,
        checkIntervalMinutes: 15,
        firstEmailDelayHours: 1,
        reminderEmailDelayHours: 24,
        finalEmailDelayHours: 48,
        maxRecoveryEmails: 3,
        finishedRetentionDays: 90,
        requireMarketingConsent: false,
      },
      email: {
        defaultFromAddress: null,
        defaultFromName: null,
        defaultReplyToAddress: null,
        theme: {
          primaryColor: "#007bff",
          textColor: "#333333",
          backgroundColor: "#f4f4f4",
          fontFamily: "'Helvetica Neue', Helvetica, Arial, sans-serif",
          secondaryTextColor: "#666666",
          contentBackgroundColor: "#ffffff",
        },
      },
      ucp: {
        termsUrl: null,
        privacyUrl: null,
      },
    };

    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: configuration }));

    const result = await MerchelloApi.getStoreConfiguration();

    expect(result.error).toBeUndefined();
    expect(result.data).toEqual(configuration);
    expect(fetchMock).toHaveBeenCalledWith(
      "/umbraco/api/v1/settings/store-configuration",
      expect.objectContaining({ method: "GET" })
    );
  });

  it("calls store-configuration PUT endpoint with a serialized payload", async () => {
    const payload = {
      storeKey: "default",
      store: {
        invoiceNumberPrefix: "INV-",
        name: "Updated Store",
        email: "test@example.com",
        phone: null,
        websiteUrl: "https://example.com",
        address: "123 Commerce Street\nNew York, NY 10001\nUnited States",
        logoMediaKey: null,
        logoUrl: null,
        displayPricesIncTax: true,
        showStockLevels: true,
        lowStockThreshold: 5,
        storeCurrencyCode: "USD",
        defaultShippingCountry: "US",
        isCurrencyLocked: false,
        storeMode: "simple" as const,
        defaultWarehouseId: null,
        setupCompleted: true,
      },
      invoiceReminders: {
        reminderDaysBeforeDue: 7,
        overdueReminderIntervalDays: 7,
        maxOverdueReminders: 3,
        checkIntervalHours: 24,
      },
      policies: {
        termsContent: null,
        privacyContent: null,
      },
      checkout: {
        headerBackgroundImageMediaKey: null,
        headerBackgroundImageUrl: null,
        headerBackgroundColor: null,
        logoPosition: "Left",
        logoMaxWidth: 200,
        primaryColor: "#000000",
        accentColor: "#0066FF",
        backgroundColor: "#FFFFFF",
        textColor: "#333333",
        errorColor: "#DC2626",
        headingFontFamily: "system-ui",
        bodyFontFamily: "system-ui",
        billingPhoneRequired: true,
        confirmationRedirectUrl: null,
        customScriptUrl: "/js/checkout-analytics.js",
        orderTerms: {
          showCheckbox: true,
          checkboxText: "I agree to terms",
          checkboxRequired: true,
        },
      },
      abandonedCheckout: {
        enabled: true,
        abandonmentThresholdHours: 1,
        recoveryExpiryDays: 30,
        checkIntervalMinutes: 15,
        firstEmailDelayHours: 1,
        reminderEmailDelayHours: 24,
        finalEmailDelayHours: 48,
        maxRecoveryEmails: 3,
        finishedRetentionDays: 90,
        requireMarketingConsent: false,
      },
      email: {
        defaultFromAddress: null,
        defaultFromName: null,
        defaultReplyToAddress: null,
        theme: {
          primaryColor: "#007bff",
          textColor: "#333333",
          backgroundColor: "#f4f4f4",
          fontFamily: "'Helvetica Neue', Helvetica, Arial, sans-serif",
          secondaryTextColor: "#666666",
          contentBackgroundColor: "#ffffff",
        },
      },
      ucp: {
        termsUrl: null,
        privacyUrl: null,
      },
    };

    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: payload }));

    const request = {
      storeKey: "default",
      changes: [{ field: "store.pricesIncludeTax", value: true, expectedValue: false }],
    };
    const result = await MerchelloApi.changeStoreConfiguration(request);

    expect(result.error).toBeUndefined();
    expect(result.data).toEqual(payload);
    expect(fetchMock).toHaveBeenCalledWith(
      "/umbraco/api/v1/settings/store-configuration",
      expect.objectContaining({
        method: "PATCH",
        body: JSON.stringify(request),
      })
    );
  });

  it("keeps the current values of a refused settings save", async () => {
    const settingConflicts = [{ field: "store.name", expectedValue: "Old", currentValue: "Anna" }];
    fetchMock.mockResolvedValueOnce(
      createMockResponse({ ok: false, status: 409, jsonData: { errors: ["Changed."], settingConflicts } }),
    );

    const { error } = await MerchelloApi.changeStoreConfiguration({ storeKey: "default", changes: [] });

    expect(error).toBeInstanceOf(SettingConflictError);
    expect((error as SettingConflictError).settingConflicts).toEqual(settingConflicts);
    expect(error?.message).toContain("Changed.");
  });

  it("tells a discount that somebody else changed apart from other refused saves", async () => {
    const update = { id: "d1", dateUpdated: "2026-12-25T10:00:00.1234567Z" } as Parameters<typeof MerchelloApi.updateDiscount>[1];
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ ok: false, status: 409, jsonData: { errors: ["Load again."], isChangedSinceLoaded: true } }))
      .mockResolvedValueOnce(createMockResponse({ ok: false, status: 409, jsonData: { errors: ["Something else."] } }));

    const changed = await MerchelloApi.updateDiscount("d1", update);
    const other = await MerchelloApi.updateDiscount("d1", update);

    expect(changed.error).toBeInstanceOf(ChangedSinceLoadedError);
    expect(changed.error?.message).toContain("Load again.");
    expect(other.error).toBeInstanceOf(Error);
    expect(other.error).not.toBeInstanceOf(ChangedSinceLoadedError);
    // The version goes back exactly as it came: a JavaScript date would lose the last digits
    expect(JSON.parse(fetchMock.mock.calls[0][1].body).dateUpdated).toBe("2026-12-25T10:00:00.1234567Z");
  });

  it("calls UCP flow tester endpoints with expected routes, verbs, and payloads", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { strictModeAvailable: false } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "manifest" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "create_session" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "get_session" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "update_session" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "complete_session" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "cancel_session" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { step: "get_order" } }));

    const manifestRequest = { modeRequested: "strict", agentId: "agent-1" };
    const createRequest = {
      modeRequested: "strict",
      request: {
        currency: "USD",
        lineItems: [{ id: "li-1", quantity: 1, item: { id: "prod-1", title: "Test", price: 1000 } }],
      },
    };
    const getRequest = { modeRequested: "adapter", sessionId: "session-1" };
    const updateRequest = {
      modeRequested: "adapter",
      sessionId: "session-1",
      request: {
        buyer: {
          email: "buyer@example.com",
        },
      },
    };
    const completeRequest = {
      modeRequested: "adapter",
      sessionId: "session-1",
      dryRun: true,
      request: {
        paymentHandlerId: "manual:manual",
      },
    };
    const cancelRequest = { modeRequested: "adapter", sessionId: "session-1" };
    const orderRequest = { modeRequested: "adapter", orderId: "order-1" };

    await MerchelloApi.getUcpFlowDiagnostics();
    await MerchelloApi.ucpTestManifest(manifestRequest);
    await MerchelloApi.ucpTestCreateSession(createRequest);
    await MerchelloApi.ucpTestGetSession(getRequest);
    await MerchelloApi.ucpTestUpdateSession(updateRequest);
    await MerchelloApi.ucpTestCompleteSession(completeRequest);
    await MerchelloApi.ucpTestCancelSession(cancelRequest);
    await MerchelloApi.ucpTestGetOrder(orderRequest);

    const [diagnosticsUrl, diagnosticsInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [manifestUrl, manifestInit] = fetchMock.mock.calls[1] as [string, RequestInit];
    const [createUrl, createInit] = fetchMock.mock.calls[2] as [string, RequestInit];
    const [getUrl, getInit] = fetchMock.mock.calls[3] as [string, RequestInit];
    const [updateUrl, updateInit] = fetchMock.mock.calls[4] as [string, RequestInit];
    const [completeUrl, completeInit] = fetchMock.mock.calls[5] as [string, RequestInit];
    const [cancelUrl, cancelInit] = fetchMock.mock.calls[6] as [string, RequestInit];
    const [orderUrl, orderInit] = fetchMock.mock.calls[7] as [string, RequestInit];

    expect(diagnosticsUrl).toBe("/umbraco/api/v1/ucp-test/diagnostics");
    expect(diagnosticsInit.method).toBe("GET");

    expect(manifestUrl).toBe("/umbraco/api/v1/ucp-test/manifest");
    expect(manifestInit.method).toBe("POST");
    expect(manifestInit.body).toBe(JSON.stringify(manifestRequest));

    expect(createUrl).toBe("/umbraco/api/v1/ucp-test/sessions/create");
    expect(createInit.method).toBe("POST");
    expect(createInit.body).toBe(JSON.stringify(createRequest));

    expect(getUrl).toBe("/umbraco/api/v1/ucp-test/sessions/get");
    expect(getInit.method).toBe("POST");
    expect(getInit.body).toBe(JSON.stringify(getRequest));

    expect(updateUrl).toBe("/umbraco/api/v1/ucp-test/sessions/update");
    expect(updateInit.method).toBe("POST");
    expect(updateInit.body).toBe(JSON.stringify(updateRequest));

    expect(completeUrl).toBe("/umbraco/api/v1/ucp-test/sessions/complete");
    expect(completeInit.method).toBe("POST");
    expect(completeInit.body).toBe(JSON.stringify(completeRequest));

    expect(cancelUrl).toBe("/umbraco/api/v1/ucp-test/sessions/cancel");
    expect(cancelInit.method).toBe("POST");
    expect(cancelInit.body).toBe(JSON.stringify(cancelRequest));

    expect(orderUrl).toBe("/umbraco/api/v1/ucp-test/orders/get");
    expect(orderInit.method).toBe("POST");
    expect(orderInit.body).toBe(JSON.stringify(orderRequest));
  });

  it("parses plain text responses for GET endpoints", async () => {
    fetchMock.mockResolvedValueOnce(
      createMockResponse({
        contentType: "text/plain",
        textData: "pong",
      })
    );

    const result = await MerchelloApi.ping();

    expect(result.error).toBeUndefined();
    expect(result.data).toBe("pong");
  });

  it("applies configured baseUrl, credentials, auth token, and query string filtering", async () => {
    setApiConfig({
      baseUrl: "https://api.example.test",
      credentials: "include",
      token: async () => "token-123",
    });

    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: { items: [] } }));

    await MerchelloApi.getOrders({
      page: 2,
      pageSize: 25,
      sortDir: "desc",
      search: "",
      sortBy: undefined,
    });

    expect(fetchMock).toHaveBeenCalledWith(
      "https://api.example.test/umbraco/api/v1/orders?page=2&pageSize=25&sortDir=desc",
      expect.objectContaining({
        method: "GET",
        credentials: "include",
        headers: expect.objectContaining({
          "Content-Type": "application/json",
          Authorization: "Bearer token-123",
        }),
      })
    );
  });

  it("supports Umbraco 19 cookie-only auth mode without Authorization header and tracks isApiAuthReady()", async () => {
    let authorized = false;
    setApiConfig({
      token: undefined,
      baseUrl: "",
      credentials: "include",
      isAuthorized: () => authorized,
    });

    expect(isApiAuthReady()).toBe(false);
    authorized = true;
    expect(isApiAuthReady()).toBe(true);

    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: "pong" }));
    await MerchelloApi.ping();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(init.credentials).toBe("include");
    const headers = init.headers as Record<string, string>;
    expect(headers["Authorization"]).toBeUndefined();
  });

  it("signals activity on successful responses and timeout on 401 responses", async () => {
    const onActivity = vi.fn();
    const onUnauthorized = vi.fn();
    setApiConfig({
      token: undefined,
      baseUrl: "",
      credentials: "include",
      onActivity,
      onUnauthorized,
    });

    fetchMock.mockResolvedValueOnce(createMockResponse({ ok: true, status: 200, jsonData: "pong" }));
    await MerchelloApi.ping();
    expect(onActivity).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).not.toHaveBeenCalled();

    fetchMock.mockResolvedValueOnce(createMockResponse({ ok: false, status: 401, statusText: "Unauthorized", textData: "" }));
    const result = await MerchelloApi.ping();
    expect(result.error).toBeDefined();
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
    expect(onActivity).toHaveBeenCalledTimes(1);
  });

  it("builds list queries by excluding empty values but keeping false and zero", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: { items: [] } }));

    await MerchelloApi.getWebhookSubscriptions({
      isActive: false,
      page: 0,
      pageSize: 20,
      searchTerm: "",
      sortBy: undefined,
    });

    const [url] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("/umbraco/api/v1/webhooks?");
    expect(url).toContain("isActive=false");
    expect(url).toContain("page=0");
    expect(url).toContain("pageSize=20");
    expect(url).not.toContain("searchTerm=");
    expect(url).not.toContain("sortBy=");
  });

  it("builds customer lookup query params when values are provided", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: [] }));

    await MerchelloApi.searchCustomers("user+tag@example.com", "John Doe");

    const [url] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("/umbraco/api/v1/orders/customer-lookup?");
    expect(url).toContain("email=user%2Btag%40example.com");
    expect(url).toContain("name=John+Doe");
  });

  it("serializes repeated query parameters for multi-status webhook delivery filters", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: { items: [] } }));

    await MerchelloApi.getWebhookDeliveries("sub-1", {
      statuses: [0, 4],
      page: 2,
      pageSize: 10,
    });

    const [url] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("/umbraco/api/v1/webhooks/sub-1/deliveries?");
    expect(url).toContain("statuses=0");
    expect(url).toContain("statuses=4");
    expect(url).toContain("page=2");
    expect(url).toContain("pageSize=10");
  });

  it("encodes email path segments in customer order queries", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: [] }));

    await MerchelloApi.getCustomerOrders("user+tag@example.com");

    expect(fetchMock).toHaveBeenCalledWith(
      "/umbraco/api/v1/orders/customer/user%2Btag%40example.com",
      expect.objectContaining({ method: "GET" })
    );
  });

  it("encodes query values for discount code availability checks", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: { isAvailable: true, available: true } }));

    await MerchelloApi.checkDiscountCodeAvailable("SAVE 10%", "disc/123");

    const [url] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("/umbraco/api/v1/discounts/validate-code?");
    expect(url).toContain("code=SAVE+10%25");
    expect(url).toContain("excludeId=disc%2F123");
  });

  it("uses POST for discount activate and deactivate endpoints", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { id: "discount-1" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { id: "discount-1" } }));

    await MerchelloApi.activateDiscount("discount-1");
    await MerchelloApi.deactivateDiscount("discount-1");

    const [, activateInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [, deactivateInit] = fetchMock.mock.calls[1] as [string, RequestInit];
    expect(activateInit.method).toBe("POST");
    expect(deactivateInit.method).toBe("POST");
  });

  it("encodes topic names for email metadata endpoints", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: [] }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: [] }));

    const topic = "Order Created/Updated";
    await MerchelloApi.getTopicTokens(topic);
    await MerchelloApi.getTopicAttachments(topic);

    const [tokensUrl] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [attachmentsUrl] = fetchMock.mock.calls[1] as [string, RequestInit];

    expect(tokensUrl).toBe("/umbraco/api/v1/emails/topics/Order%20Created%2FUpdated/tokens");
    expect(attachmentsUrl).toBe(
      "/umbraco/api/v1/emails/topics/Order%20Created%2FUpdated/attachments"
    );
  });

  it("calls manual seed-data endpoints with expected HTTP methods", async () => {
    fetchMock
      .mockResolvedValueOnce(
        createMockResponse({
          jsonData: {
            isEnabled: true,
            isInstalled: false,
          },
        })
      )
      .mockResolvedValueOnce(
        createMockResponse({
          jsonData: {
            success: true,
            isInstalled: true,
            message: "Seed data installed successfully.",
          },
        })
      );

    await MerchelloApi.getSeedDataStatus();
    await MerchelloApi.installSeedData();

    const [statusUrl, statusInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [installUrl, installInit] = fetchMock.mock.calls[1] as [string, RequestInit];

    expect(statusUrl).toBe("/umbraco/api/v1/seed-data/status");
    expect(statusInit.method).toBe("GET");

    expect(installUrl).toBe("/umbraco/api/v1/seed-data/install");
    expect(installInit.method).toBe("POST");
  });

  it("sends JSON bodies for POST endpoints and parses JSON responses", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ jsonData: { id: "discount-1" } }));

    const request = {
      name: "Summer Sale",
      category: 1,
      isAutomatic: false,
      discountCode: "SUMMER10",
      startsAtUtc: null,
      endsAtUtc: null,
      maxUses: null,
      maxUsesPerCustomer: null,
      priority: 1000,
      stackable: false,
      stopProcessing: false,
      targetRules: [],
      eligibilityRules: [],
      action: null,
      usageRestrictions: null,
    };

    const result = await MerchelloApi.createDiscount(request as never);

    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(init.method).toBe("POST");
    expect(init.body).toBe(JSON.stringify(request));
    expect(result.data).toEqual({ id: "discount-1" });
    expect(result.error).toBeUndefined();
  });

  it("returns explicit response text errors for failing POST requests", async () => {
    fetchMock.mockResolvedValueOnce(
      createMockResponse({
        ok: false,
        status: 400,
        statusText: "Bad Request",
        textData: "Validation failed",
      })
    );

    const result = await MerchelloApi.createDiscount({} as never);

    expect(result.data).toBeUndefined();
    expect(result.error?.message).toBe("Validation failed");
  });

  it("falls back to HTTP status errors when failing PUT requests return empty text", async () => {
    fetchMock.mockResolvedValueOnce(
      createMockResponse({
        ok: false,
        status: 500,
        statusText: "Server Error",
        textData: "",
      })
    );

    const result = await MerchelloApi.activateTaxProvider("avalara");

    expect(result.data).toBeUndefined();
    expect(result.error?.message).toBe("HTTP 500: Server Error");
  });

  it.each([
    [401, "You are signed out. Sign in again and try once more."],
    [403, "You do not have permission to do this."],
    [413, "This is too large to upload."],
    [500, "HTTP 500"],
  ])("says in words what a %i without a text means", async (status, message) => {
    fetchMock.mockResolvedValue(createMockResponse({ ok: false, status, statusText: "", textData: "" }));

    expect((await MerchelloApi.getSettings()).error?.message).toBe(message);
    expect((await MerchelloApi.downloadProductSyncExport("run-1")).error?.message).toBe(message);
  });

  it("returns undefined data for non-json POST success responses", async () => {
    fetchMock.mockResolvedValueOnce(
      createMockResponse({
        contentType: "text/plain",
        textData: "ok",
      })
    );

    const result = await MerchelloApi.retryDelivery("delivery-1");

    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(init.method).toBe("POST");
    expect(init.body).toBeUndefined();
    expect(result.data).toBeUndefined();
    expect(result.error).toBeUndefined();
  });

  it("handles DELETE success and failure responses", async () => {
    fetchMock.mockResolvedValueOnce(createMockResponse({ ok: true }));
    const success = await MerchelloApi.deleteDiscount("discount-1");
    expect(success.error).toBeUndefined();

    fetchMock.mockResolvedValueOnce(
      createMockResponse({
        ok: false,
        status: 404,
        statusText: "Not Found",
        textData: "Not found",
      })
    );
    const failure = await MerchelloApi.deleteDiscount("discount-2");
    expect(failure.error?.message).toBe("Not found");
  });

  it("returns thrown fetch errors without crashing", async () => {
    fetchMock.mockRejectedValueOnce(new Error("network down"));

    const result = await MerchelloApi.getSettings();

    expect(result.data).toBeUndefined();
    expect(result.error?.message).toBe("network down");
  });

  it("uses fulfilment test endpoints with correct routes, verbs, and payloads", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { success: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { success: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: [] }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { success: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { id: "sync-1" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { id: "sync-2" } }));

    const orderPayload = {
      customerEmail: "customer@example.com",
      orderNumber: "TEST-ORDER-1",
      shippingAddress: {
        name: "Test Customer",
        addressOne: "123 Test Street",
        townCity: "Test City",
        countyState: "CA",
        postalCode: "90210",
        countryCode: "US",
      },
      lineItems: [{ sku: "SKU-1", name: "Item", quantity: 1, unitPrice: 10 }],
      useRealSandbox: true,
    };

    const webhookPayload = {
      eventType: "order.shipped",
      providerReference: "REF-1",
    };

    await MerchelloApi.testFulfilmentProvider("cfg-1");
    await MerchelloApi.testFulfilmentOrderSubmission("cfg-1", orderPayload);
    await MerchelloApi.getFulfilmentWebhookEventTemplates("cfg-1");
    await MerchelloApi.simulateFulfilmentWebhook("cfg-1", webhookPayload);
    await MerchelloApi.testFulfilmentProductSync("cfg-1");
    await MerchelloApi.testFulfilmentInventorySync("cfg-1");

    const [connectionUrl, connectionInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [orderUrl, orderInit] = fetchMock.mock.calls[1] as [string, RequestInit];
    const [eventsUrl, eventsInit] = fetchMock.mock.calls[2] as [string, RequestInit];
    const [simulateUrl, simulateInit] = fetchMock.mock.calls[3] as [string, RequestInit];
    const [productSyncUrl, productSyncInit] = fetchMock.mock.calls[4] as [string, RequestInit];
    const [inventorySyncUrl, inventorySyncInit] = fetchMock.mock.calls[5] as [string, RequestInit];

    expect(connectionUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/connection");
    expect(connectionInit.method).toBe("POST");

    expect(orderUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/order");
    expect(orderInit.method).toBe("POST");
    expect(orderInit.body).toBe(JSON.stringify(orderPayload));

    expect(eventsUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/webhook-events");
    expect(eventsInit.method).toBe("GET");

    expect(simulateUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/simulate-webhook");
    expect(simulateInit.method).toBe("POST");
    expect(simulateInit.body).toBe(JSON.stringify(webhookPayload));

    expect(productSyncUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/product-sync");
    expect(productSyncInit.method).toBe("POST");

    expect(inventorySyncUrl).toBe("/umbraco/api/v1/fulfilment-providers/cfg-1/test/inventory-sync");
    expect(inventorySyncInit.method).toBe("POST");
  });

  it("posts multipart form-data for product import validation and start", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { isValid: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { id: "run-1" } }));

    const file = new File(["Handle,Title\nshirt,Shirt"], "products.csv", { type: "text/csv" });

    await MerchelloApi.validateProductImport(file, {
      profile: 0,
      maxIssues: 50,
    });
    await MerchelloApi.startProductImport(file, {
      profile: 1,
      continueOnImageFailure: true,
      maxIssues: null,
    });

    const [validateUrl, validateInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [startUrl, startInit] = fetchMock.mock.calls[1] as [string, RequestInit];

    expect(validateUrl).toBe("/umbraco/api/v1/product-sync/imports/validate");
    expect(validateInit.method).toBe("POST");
    expect(validateInit.body).toBeInstanceOf(FormData);
    expect((validateInit.headers as Record<string, string>)["Content-Type"]).toBeUndefined();
    const validateFormData = validateInit.body as FormData;
    expect(validateFormData.get("profile")).toBe("0");
    expect(validateFormData.get("maxIssues")).toBe("50");
    expect(validateFormData.get("file")).toBe(file);

    expect(startUrl).toBe("/umbraco/api/v1/product-sync/imports/start");
    expect(startInit.method).toBe("POST");
    expect(startInit.body).toBeInstanceOf(FormData);
    expect((startInit.headers as Record<string, string>)["Content-Type"]).toBeUndefined();
    const startFormData = startInit.body as FormData;
    expect(startFormData.get("profile")).toBe("1");
    expect(startFormData.get("continueOnImageFailure")).toBe("true");
    expect(startFormData.get("file")).toBe(file);
  });

  it("builds product sync run and issue query parameters", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { items: [] } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { items: [] } }));

    await MerchelloApi.getProductSyncRuns({
      direction: 0,
      status: 1,
      page: 2,
      pageSize: 25,
    });
    await MerchelloApi.getProductSyncRunIssues("run-1", {
      severity: 2,
      page: 3,
      pageSize: 100,
    });

    const [runsUrl, runsInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    const [issuesUrl, issuesInit] = fetchMock.mock.calls[1] as [string, RequestInit];

    expect(runsUrl).toContain("/umbraco/api/v1/product-sync/runs?");
    expect(runsUrl).toContain("direction=0");
    expect(runsUrl).toContain("status=1");
    expect(runsUrl).toContain("page=2");
    expect(runsUrl).toContain("pageSize=25");
    expect(runsInit.method).toBe("GET");

    expect(issuesUrl).toContain("/umbraco/api/v1/product-sync/runs/run-1/issues?");
    expect(issuesUrl).toContain("severity=2");
    expect(issuesUrl).toContain("page=3");
    expect(issuesUrl).toContain("pageSize=100");
    expect(issuesInit.method).toBe("GET");
  });

  it("downloads product sync export artifacts and parses filename", async () => {
    const blob = new Blob(["csv-data"], { type: "text/csv" });

    fetchMock.mockResolvedValueOnce({
      ok: true,
      status: 200,
      statusText: "OK",
      headers: {
        get: (name: string) => {
          if (name.toLowerCase() === "content-disposition") {
            return 'attachment; filename="shopify-export.csv"';
          }
          return null;
        },
      } as Headers,
      blob: vi.fn().mockResolvedValue(blob),
      text: vi.fn().mockResolvedValue(""),
    } as unknown as Response);

    const result = await MerchelloApi.downloadProductSyncExport("run-1");

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("/umbraco/api/v1/product-sync/runs/run-1/download");
    expect(init.method).toBe("GET");
    expect((init.headers as Record<string, string>)["Content-Type"]).toBeUndefined();
    expect(result.error).toBeUndefined();
    expect(result.fileName).toBe("shopify-export.csv");
    expect(result.blob).toBe(blob);
  });

  it("calls store setup, store mode, and currency endpoints with expected routes and verbs", async () => {
    fetchMock
      .mockResolvedValueOnce(createMockResponse({ jsonData: { setupCompleted: false, isSimpleMode: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { success: true, sampleDataInstalled: false } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { setupCompleted: true, storeMode: "simple" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { dismissed: true } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { storeKey: "default" } }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: [{ code: "GBP", symbol: "£", decimalPlaces: 2, name: "British Pound" }] }))
      .mockResolvedValueOnce(createMockResponse({ jsonData: { success: true, itemsImported: 78, storefrontUrl: "/" } }));

    await MerchelloApi.getSetupStatus();
    await MerchelloApi.completeSetup({
      storeMode: "simple",
      storeName: "My Shop",
      storeCurrencyCode: "GBP",
      defaultShippingCountry: "GB",
      displayPricesIncTax: true,
      configureTax: true,
      taxGroupName: "UK VAT",
      taxRate: 20,
      isShippingTaxable: true,
      shippingRegionMode: "domestic",
      shippingCountryCodes: ["GB"],
      shippingOptions: [],
      installSampleData: false,
      installStarterKit: true,
    });
    await MerchelloApi.skipSetup();
    await MerchelloApi.setGettingStartedDismissed(true);
    await MerchelloApi.switchStoreMode("advanced");
    await MerchelloApi.getCurrencies();
    await MerchelloApi.installStarterKit();

    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "/umbraco/api/v1/setup/status",
      expect.objectContaining({ method: "GET" })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "/umbraco/api/v1/setup/complete",
      expect.objectContaining({ method: "POST" })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      3,
      "/umbraco/api/v1/setup/skip",
      expect.objectContaining({ method: "POST" })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      4,
      "/umbraco/api/v1/setup/getting-started",
      expect.objectContaining({ method: "POST", body: JSON.stringify({ dismissed: true }) })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      5,
      "/umbraco/api/v1/settings/store-mode",
      expect.objectContaining({ method: "PUT", body: JSON.stringify({ storeMode: "advanced" }) })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      6,
      "/umbraco/api/v1/currencies",
      expect.objectContaining({ method: "GET" })
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      7,
      "/umbraco/api/v1/setup/install-starter-kit",
      expect.objectContaining({ method: "POST" })
    );
  });

  it("extracts readable messages from RFC 7807 ValidationProblemDetails, errorMessage JSON, and JSON-quoted strings", async () => {
    fetchMock
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 400,
          statusText: "Bad Request",
          textData: JSON.stringify({
            title: "One or more validation errors occurred.",
            errors: {
              Reason: ["Cancellation reason is required."],
              Amount: ["Amount must be greater than zero."],
            },
          }),
        })
      )
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 400,
          statusText: "Bad Request",
          textData: JSON.stringify({ errorMessage: "Cannot edit a cancelled invoice." }),
        })
      )
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 400,
          statusText: "Bad Request",
          textData: JSON.stringify("Order cannot be cancelled once fulfilled."),
        })
      );

    const problemResult = await MerchelloApi.cancelInvoice("inv-1", "");
    expect(problemResult.error?.message).toContain("Cancellation reason is required.");
    expect(problemResult.error?.message).toContain("Amount must be greater than zero.");

    const errorMessageResult = await MerchelloApi.cancelInvoice("inv-1", "test");
    expect(errorMessageResult.error?.message).toBe("Cannot edit a cancelled invoice.");

    const quotedResult = await MerchelloApi.cancelInvoice("inv-1", "test");
    expect(quotedResult.error?.message).toBe("Order cannot be cancelled once fulfilled.");
  });

  it("validates PDF content-type and parses RFC 5987 filename on statement downloads", async () => {
    const pdfBlob = new Blob(["%PDF-1.4"], { type: "application/pdf" });

    fetchMock
      .mockResolvedValueOnce({
        ok: true,
        status: 200,
        statusText: "OK",
        headers: {
          get: (name: string) => {
            const lower = name.toLowerCase();
            if (lower === "content-type") return "application/pdf";
            if (lower === "content-disposition") {
              return "attachment; filename=\"fallback.pdf\"; filename*=UTF-8''statement%202026.pdf";
            }
            if (lower === "x-merchello-statement-omitted-invoices") {
              return "2";
            }
            return null;
          },
        } as Headers,
        blob: vi.fn().mockResolvedValue(pdfBlob),
        text: vi.fn().mockResolvedValue(""),
      } as unknown as Response)
      .mockResolvedValueOnce({
        ok: true,
        status: 200,
        statusText: "OK",
        headers: {
          get: (name: string) => (name.toLowerCase() === "content-type" ? "text/html" : null),
        } as Headers,
        blob: vi.fn().mockResolvedValue(new Blob(["<html>login</html>"], { type: "text/html" })),
        text: vi.fn().mockResolvedValue("<html>login</html>"),
      } as unknown as Response);

    const okResult = await MerchelloApi.downloadCustomerStatement("cust-1");
    expect(okResult.error).toBeUndefined();
    expect(okResult.filename).toBe("statement 2026.pdf");
    expect(okResult.blob).toBe(pdfBlob);
    expect(okResult.omittedInvoiceCount).toBe(2);

    const htmlResult = await MerchelloApi.downloadCustomerStatement("cust-1");
    expect(htmlResult.blob).toBeUndefined();
    expect(htmlResult.error?.message).toContain("PDF");
  });

  it("tells the server when staff confirm that the provider does not have the order", async () => {
    fetchMock.mockImplementation(() => Promise.resolve(createMockResponse({ jsonData: { orderId: "ord-1" } })));

    await MerchelloApi.releaseOrderFulfillment("ord-1");
    await MerchelloApi.releaseOrderFulfillment("ord-1", true);
    await MerchelloApi.retryOrderFulfillment("ord-1", true);

    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
      "/umbraco/api/v1/orders/ord-1/fulfillment/release",
      "/umbraco/api/v1/orders/ord-1/fulfillment/release?isConfirmedNotReceived=true",
      "/umbraco/api/v1/orders/ord-1/fulfillment/retry?isConfirmedNotReceived=true",
    ]);
  });

  it("calls retryOrderFulfillment endpoint and forwards customerId on getOutstandingInvoices", async () => {
    fetchMock
      .mockResolvedValueOnce(
        createMockResponse({ jsonData: { orderId: "ord-1", submitted: true, alreadySubmitted: false, message: "Submitted" } })
      )
      .mockResolvedValueOnce(createMockResponse({ jsonData: { items: [], page: 1, pageSize: 50, totalItems: 0, totalPages: 0 } }));

    await MerchelloApi.retryOrderFulfillment("ord-1");
    await MerchelloApi.getOutstandingInvoices({
      customerId: "cust-99",
      accountCustomersOnly: false,
      sortBy: "total",
      sortDirection: "desc",
    });

    const [retryUrl, retryInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(retryUrl).toBe("/umbraco/api/v1/orders/ord-1/fulfillment/retry");
    expect(retryInit.method).toBe("POST");

    const [outstandingUrl] = fetchMock.mock.calls[1] as [string, RequestInit];
    expect(outstandingUrl).toContain("customerId=cust-99");
    expect(outstandingUrl).toContain("accountCustomersOnly=false");
    expect(outstandingUrl).toContain("sortBy=total");
    expect(outstandingUrl).toContain("sortDirection=desc");
  });

  it("falls back to HTTP status error instead of exposing raw HTML or DeveloperExceptionPage headers", async () => {
    const devExceptionBody = [
      "System.InvalidOperationException: Nullable object must have a value.",
      "   at Microsoft.Data.SqlClient.SqlDataReader.GetBoolean(Int32 i)",
      "",
      "HEADERS",
      "=======",
      "Cookie: UMB_UCONTEXT=secret-session-cookie",
    ].join("\n");

    fetchMock
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 500,
          statusText: "Internal Server Error",
          contentType: "text/plain",
          textData: devExceptionBody,
        })
      )
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 502,
          statusText: "Bad Gateway",
          contentType: "text/html",
          textData: "<!DOCTYPE html><html><body>502 Bad Gateway</body></html>",
        })
      )
      .mockResolvedValueOnce(
        createMockResponse({
          ok: false,
          status: 400,
          statusText: "Bad Request",
          contentType: "text/plain",
          textData: "x".repeat(350),
        })
      );

    const devExceptionResult = await MerchelloApi.getSettings();
    expect(devExceptionResult.error?.message).toBe("HTTP 500: Internal Server Error");
    expect(devExceptionResult.error?.message).not.toContain("HEADERS");
    expect(devExceptionResult.error?.message).not.toContain("UMB_UCONTEXT");

    const htmlResult = await MerchelloApi.getSettings();
    expect(htmlResult.error?.message).toBe("HTTP 502: Bad Gateway");
    expect(htmlResult.error?.message).not.toContain("<html");

    const longTextResult = await MerchelloApi.getSettings();
    expect(longTextResult.error?.message?.length).toBe(300);
    expect(longTextResult.error?.message?.endsWith("...")).toBe(true);
  });
});
