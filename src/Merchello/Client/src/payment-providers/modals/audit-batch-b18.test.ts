import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getTaxProviderFieldsMock = vi.fn();
const saveTaxProviderSettingsMock = vi.fn();
const getExchangeRateProviderFieldsMock = vi.fn();
const saveExchangeRateProviderSettingsMock = vi.fn();
const getReviewProviderFieldsMock = vi.fn();
const saveReviewProviderSettingsMock = vi.fn();
const getPaymentProviderFieldsMock = vi.fn();
const updatePaymentProviderMock = vi.fn();
const getShippingProviderFieldsMock = vi.fn();
const updateShippingProviderMock = vi.fn();
const getFulfilmentProviderFieldsMock = vi.fn();
const getFulfilmentProviderConfigurationMock = vi.fn();
const updateFulfilmentProviderMock = vi.fn();
const getPaymentProviderMethodsMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(): void {}
      observe(): void {}
      _submitModal(): void {
        this.modalContext?.submit();
      }
      _rejectModal(): void {
        this.modalContext?.reject();
      }
    },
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
    getTaxProviderFields: (...args: unknown[]) => getTaxProviderFieldsMock(...args),
    saveTaxProviderSettings: (...args: unknown[]) => saveTaxProviderSettingsMock(...args),
    getExchangeRateProviderFields: (...args: unknown[]) => getExchangeRateProviderFieldsMock(...args),
    saveExchangeRateProviderSettings: (...args: unknown[]) => saveExchangeRateProviderSettingsMock(...args),
    getReviewProviderFields: (...args: unknown[]) => getReviewProviderFieldsMock(...args),
    saveReviewProviderSettings: (...args: unknown[]) => saveReviewProviderSettingsMock(...args),
    getPaymentProviderFields: (...args: unknown[]) => getPaymentProviderFieldsMock(...args),
    updatePaymentProvider: (...args: unknown[]) => updatePaymentProviderMock(...args),
    getShippingProviderFields: (...args: unknown[]) => getShippingProviderFieldsMock(...args),
    updateShippingProvider: (...args: unknown[]) => updateShippingProviderMock(...args),
    getFulfilmentProviderFields: (...args: unknown[]) => getFulfilmentProviderFieldsMock(...args),
    getFulfilmentProviderConfiguration: (...args: unknown[]) =>
      getFulfilmentProviderConfigurationMock(...args),
    updateFulfilmentProvider: (...args: unknown[]) => updateFulfilmentProviderMock(...args),
    getPaymentProviderMethods: (...args: unknown[]) => getPaymentProviderMethodsMock(...args),
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencyCode: () => "USD",
  getStoreSettings: () => ({ currencyCode: "USD" }),
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: string[]) =>
    args.reduce((acc, arg, index) => acc.replace(`%${index}%`, arg), fallback),
}));

import { MerchelloTaxProviderConfigModalElement } from "@tax/modals/tax-provider-config-modal.element.js";
import { MerchelloExchangeRateProviderConfigModalElement } from "@exchange-rate-providers/modals/exchange-rate-provider-config-modal.element.js";
import { MerchelloReviewProviderConfigModalElement } from "@reviews/modals/review-provider-config-modal.element.js";
import { MerchelloPaymentProviderConfigModalElement } from "@payment-providers/modals/payment-provider-config-modal.element.js";
import { MerchelloShippingProviderConfigModalElement } from "@shipping/modals/shipping-provider-config-modal.element.js";
import { MerchelloFulfilmentProviderConfigModalElement } from "@fulfilment-providers/modals/fulfilment-provider-config-modal.element.js";
import { MerchelloTestPaymentProviderModalElement } from "@payment-providers/modals/test-provider-modal.element.js";
import { PaymentIntegrationType } from "@payment-providers/types/payment-providers.types.js";

const SECRET_FIELDS = [
  {
    key: "apiKey",
    label: "API Key",
    fieldType: "Password",
    isRequired: true,
    isSensitive: true,
    placeholder: "Enter API key",
  },
];

async function settle(el: { updateComplete: Promise<boolean> }): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
}

describe("Audit Batch B18 (S13-02 & S13-03)", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getTaxProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getExchangeRateProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getReviewProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getPaymentProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getShippingProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getFulfilmentProviderFieldsMock.mockResolvedValue({ data: SECRET_FIELDS });
    getPaymentProviderMethodsMock.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("S13-02: all 6 provider modals require credentials and never treat inherited global masks as saved store secrets", async () => {
    // 1. Tax modal
    const taxEl = new MerchelloTaxProviderConfigModalElement();
    taxEl.data = {
      provider: {
        alias: "avalara",
        displayName: "Avalara",
        supportsRealTimeCalculation: true,
        requiresApiCredentials: true,
        isActive: true,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
      },
    };
    document.body.appendChild(taxEl);
    await settle(taxEl);
    const taxInput = taxEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey");
    expect(taxInput?.hasAttribute("required")).toBe(true);
    expect(taxInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    await (taxEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(saveTaxProviderSettingsMock).not.toHaveBeenCalled();

    // 2. Exchange rate modal
    const fxEl = new MerchelloExchangeRateProviderConfigModalElement();
    fxEl.data = {
      provider: {
        alias: "openexchangerates",
        displayName: "Open Exchange Rates",
        supportsHistoricalRates: true,
        supportedCurrencies: ["USD"],
        isActive: true,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
      },
    };
    document.body.appendChild(fxEl);
    await settle(fxEl);
    const fxInput = fxEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey");
    expect(fxInput?.hasAttribute("required")).toBe(true);
    expect(fxInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    await (fxEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(saveExchangeRateProviderSettingsMock).not.toHaveBeenCalled();

    // 3. Review modal
    const revEl = new MerchelloReviewProviderConfigModalElement();
    revEl.data = {
      provider: {
        alias: "trustpilot",
        displayName: "Trustpilot",
        supportsNativeReviews: false,
        supportsProductReviews: true,
        supportsStoreReviews: false,
        supportsInvitations: true,
        supportsPhotoUploads: false,
        isActive: true,
        isConfigured: true,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
      },
    };
    document.body.appendChild(revEl);
    await settle(revEl);
    const revInput = revEl.shadowRoot?.querySelector<HTMLInputElement>("#field-apiKey");
    expect(revInput?.hasAttribute("required")).toBe(true);
    expect(revInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    revEl.shadowRoot?.querySelector<HTMLFormElement>("#review-provider-config-form")
      ?.dispatchEvent(new Event("submit", { cancelable: true }));
    await settle(revEl);
    expect(saveReviewProviderSettingsMock).not.toHaveBeenCalled();

    // 4. Payment modal (store override AND live/test mode flip)
    const payEl = new MerchelloPaymentProviderConfigModalElement();
    payEl.data = {
      provider: {
        alias: "stripe",
        displayName: "Stripe",
        supportsRefunds: true,
        supportsPartialRefunds: true,
        integrationType: PaymentIntegrationType.Redirect,
        supportsAuthAndCapture: true,
        supportsPaymentLinks: true,
        supportsVaultedPayments: true,
        isEnabled: true,
      },
      setting: {
        id: "set-1",
        providerAlias: "stripe",
        displayName: "Stripe",
        isEnabled: true,
        isTestMode: true,
        isVaultingEnabled: false,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
        sortOrder: 0,
        dateCreated: "2026-01-01",
        dateUpdated: "2026-01-01",
      },
    };
    document.body.appendChild(payEl);
    await settle(payEl);
    const payInput = payEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey");
    expect(payInput?.hasAttribute("required")).toBe(true);
    expect(payInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    await (payEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(updatePaymentProviderMock).not.toHaveBeenCalled();

    // 4b. Payment modal toggling Live <-> Test mode on own setting invalidates saved secret
    const payOwnEl = new MerchelloPaymentProviderConfigModalElement();
    payOwnEl.data = {
      provider: payEl.data.provider,
      setting: {
        ...payEl.data.setting!,
        inheritsGlobal: false,
        isStoreOverride: true,
      },
    };
    document.body.appendChild(payOwnEl);
    await settle(payOwnEl);
    const payOwnInput = payOwnEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey");
    expect(payOwnInput?.hasAttribute("required")).toBe(false);
    (payOwnEl as unknown as { _isTestMode: boolean })._isTestMode = false;
    await settle(payOwnEl);
    expect(payOwnEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey")?.hasAttribute("required")).toBe(true);
    await (payOwnEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(updatePaymentProviderMock).not.toHaveBeenCalled();

    // 5. Shipping modal
    const shipEl = new MerchelloShippingProviderConfigModalElement();
    shipEl.data = {
      provider: {
        key: "ups",
        displayName: "UPS",
        supportsRealTimeRates: true,
        supportsTracking: true,
        supportsLabelGeneration: false,
        supportsDeliveryDateSelection: false,
        supportsInternational: true,
        requiresFullAddress: true,
        isEnabled: true,
      },
      configuration: {
        id: "ship-1",
        providerKey: "ups",
        displayName: "UPS",
        isEnabled: true,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
        sortOrder: 0,
        dateCreated: "2026-01-01",
        dateUpdated: "2026-01-01",
      },
    };
    document.body.appendChild(shipEl);
    await settle(shipEl);
    const shipInput = shipEl.shadowRoot?.querySelector<HTMLInputElement>("uui-input[type='password']");
    expect(shipInput?.hasAttribute("required")).toBe(true);
    expect(shipInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    await (shipEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(updateShippingProviderMock).not.toHaveBeenCalled();

    // 6. Fulfilment modal
    getFulfilmentProviderConfigurationMock.mockResolvedValue({
      data: {
        id: "ful-1",
        providerKey: "shipbob",
        displayName: "ShipBob",
        isEnabled: true,
        inventorySyncMode: 0,
        inheritsGlobal: true,
        isStoreOverride: false,
        configuration: { apiKey: "********" },
        sortOrder: 0,
        dateCreated: "2026-01-01",
        dateUpdated: "2026-01-01",
      },
    });
    const fulEl = new MerchelloFulfilmentProviderConfigModalElement();
    fulEl.data = {
      provider: {
        key: "shipbob",
        displayName: "ShipBob",
        supportsOrderSubmission: true,
        supportsOrderCancellation: true,
        supportsWebhooks: true,
        supportsPolling: true,
        supportsProductSync: true,
        supportsInventorySync: true,
        apiStyle: 0,
        apiStyleLabel: "REST",
        isEnabled: true,
        configurationId: "ful-1",
      },
      configured: {
        key: "shipbob",
        displayName: "ShipBob",
        isEnabled: true,
        configurationId: "ful-1",
        sortOrder: 0,
        inventorySyncMode: 0,
        inventorySyncModeLabel: "Full",
        apiStyle: 0,
        apiStyleLabel: "REST",
        supportsOrderSubmission: true,
        supportsWebhooks: true,
        supportsProductSync: true,
        supportsInventorySync: true,
      },
    };
    document.body.appendChild(fulEl);
    await settle(fulEl);
    const fulInput = fulEl.shadowRoot?.querySelector<HTMLInputElement>("#apiKey");
    expect(fulInput?.hasAttribute("required")).toBe(true);
    expect(fulInput?.getAttribute("placeholder")).not.toContain("Leave blank");
    await (fulEl as unknown as { _handleSave: () => Promise<void> })._handleSave();
    expect(updateFulfilmentProviderMock).not.toHaveBeenCalled();
  });

  it("S13-03: TestPaymentProviderModal blocks javascript:/data: links, window.open, and unsafe scripts", async () => {
    const openSpy = vi.spyOn(window, "open").mockImplementation(() => null);
    try {
      const el = new MerchelloTestPaymentProviderModalElement();
      el.data = {
        setting: {
          id: "set-1",
          providerAlias: "evil-sandbox",
          displayName: "Evil Sandbox",
          isEnabled: true,
          isTestMode: true,
          isVaultingEnabled: true,
          sortOrder: 0,
          dateCreated: "2026-01-01",
          dateUpdated: "2026-01-01",
          provider: {
            alias: "evil-sandbox",
            displayName: "Evil Sandbox",
            supportsRefunds: false,
            supportsPartialRefunds: false,
            integrationType: PaymentIntegrationType.Redirect,
            supportsAuthAndCapture: false,
            supportsPaymentLinks: true,
            supportsVaultedPayments: true,
            isEnabled: true,
          },
        },
      };
      document.body.appendChild(el);
      await settle(el);

      // Unsafe session redirectUrl + javaScriptSdkUrl must not render <a href="javascript:...">
      const internal = el as unknown as {
        _activeTab: string;
        _testResult: unknown;
        _paymentLinkResult: unknown;
        _vaultSetupResult: unknown;
        _loadScript: (url: string, options?: { allowAppPluginsRelative?: boolean }) => Promise<void>;
      };

      internal._activeTab = "session";
      internal._testResult = {
        providerAlias: "evil-sandbox",
        providerName: "Evil Sandbox",
        isSuccessful: true,
        integrationType: PaymentIntegrationType.Redirect,
        redirectUrl: "javascript:alert(1)",
        javaScriptSdkUrl: "data:text/javascript,alert(1)",
      };
      await settle(el);
      expect(el.shadowRoot?.querySelector('a[href^="javascript:"]')).toBeNull();
      expect(el.shadowRoot?.querySelector('a[href^="data:"]')).toBeNull();

      // Unsafe paymentUrl must not render clickable link or call window.open
      internal._activeTab = "paymentlinks";
      internal._paymentLinkResult = {
        success: true,
        paymentUrl: "javascript:alert(2)",
      };
      await settle(el);
      expect(el.shadowRoot?.querySelector('a[href^="javascript:"]')).toBeNull();
      const openButtons = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []);
      const openLinkBtn = openButtons.find((b) => b.textContent?.includes("Open Link"));
      expect(openLinkBtn?.hasAttribute("disabled")).toBe(true);
      openLinkBtn?.dispatchEvent(new MouseEvent("click"));
      expect(openSpy).not.toHaveBeenCalled();

      // Unsafe vaultSetupResult.redirectUrl must not render <a href="data:...">
      internal._activeTab = "vault";
      internal._vaultSetupResult = {
        success: true,
        setupSessionId: "s-1",
        redirectUrl: "data:text/html,<script>alert(1)</script>",
      };
      await settle(el);
      expect(el.shadowRoot?.querySelector('a[href^="data:"]')).toBeNull();

      // _loadScript rejects javascript: and protocol-relative URLs without appending <script>
      await expect(internal._loadScript("javascript:alert(1)")).rejects.toThrow(/Blocked unsafe script URL/i);
      await expect(internal._loadScript("//evil.example/adapter.js", { allowAppPluginsRelative: true })).rejects.toThrow(
        /Blocked unsafe script URL/i,
      );
    } finally {
      openSpy.mockRestore();
    }
  });
});
