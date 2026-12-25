import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getPaymentProviderFieldsMock = vi.fn();
const createPaymentProviderMock = vi.fn();
const updatePaymentProviderMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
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
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getPaymentProviderFields: (...args: unknown[]) => getPaymentProviderFieldsMock(...args),
    createPaymentProvider: (...args: unknown[]) => createPaymentProviderMock(...args),
    updatePaymentProvider: (...args: unknown[]) => updatePaymentProviderMock(...args),
  },
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: string[]) =>
    args.reduce((acc, arg, index) => acc.replace(`%${index}%`, arg), fallback),
}));

import { MerchelloPaymentProviderConfigModalElement } from "@payment-providers/modals/payment-provider-config-modal.element.js";
import { PaymentIntegrationType } from "@payment-providers/types/payment-providers.types.js";

describe("payment-provider-config-modal", () => {
  beforeEach(() => {
    getPaymentProviderFieldsMock.mockReset();
    createPaymentProviderMock.mockReset();
    updatePaymentProviderMock.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("renders Number, Currency, and Percentage fields with decimal step and submits entered values", async () => {
    getPaymentProviderFieldsMock.mockResolvedValue({
      data: [
        {
          key: "xnoPrice",
          label: "XNO Price",
          description: "Fixed price per unit",
          fieldType: "Number",
          isRequired: true,
          isSensitive: false,
        },
        {
          key: "minAmount",
          label: "Minimum Amount",
          fieldType: "Currency",
          isRequired: false,
          isSensitive: false,
        },
        {
          key: "feePercent",
          label: "Fee Percent",
          fieldType: "Percentage",
          isRequired: false,
          isSensitive: false,
        },
      ],
    });
    createPaymentProviderMock.mockResolvedValue({ data: { id: "setting-1" } });

    const submitSpy = vi.fn();
    const el = new MerchelloPaymentProviderConfigModalElement();
    el.data = {
      provider: {
        alias: "custom-numeric",
        displayName: "Custom Numeric Provider",
        description: "Test provider",
        supportsRefunds: false,
        supportsPartialRefunds: false,
        integrationType: PaymentIntegrationType.DirectForm,
        supportsAuthAndCapture: false,
        supportsPaymentLinks: false,
        supportsVaultedPayments: false,
        isEnabled: false,
      },
    };
    el.modalContext = { submit: submitSpy, reject: vi.fn() } as never;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const priceInput = el.shadowRoot?.querySelector<HTMLInputElement>("#xnoPrice");
    const minInput = el.shadowRoot?.querySelector<HTMLInputElement>("#minAmount");
    const feeInput = el.shadowRoot?.querySelector<HTMLInputElement>("#feePercent");

    expect(priceInput).toBeTruthy();
    expect(priceInput?.getAttribute("type")).toBe("number");
    expect(priceInput?.getAttribute("step")).toBe("any");
    expect(priceInput?.hasAttribute("required")).toBe(true);

    expect(minInput).toBeTruthy();
    expect(minInput?.getAttribute("type")).toBe("number");
    expect(minInput?.getAttribute("step")).toBe("any");

    expect(feeInput).toBeTruthy();
    expect(feeInput?.getAttribute("type")).toBe("number");
    expect(feeInput?.getAttribute("step")).toBe("any");

    priceInput!.value = "0.80";
    priceInput!.dispatchEvent(new Event("input", { bubbles: true }));
    minInput!.value = "1.50";
    minInput!.dispatchEvent(new Event("input", { bubbles: true }));
    feeInput!.value = "2.5";
    feeInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    const saveButton = el.shadowRoot?.querySelector<HTMLButtonElement>('uui-button[look="primary"]');
    expect(saveButton).toBeTruthy();
    saveButton!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(createPaymentProviderMock).toHaveBeenCalledWith(
      expect.objectContaining({
        providerAlias: "custom-numeric",
        configuration: {
          xnoPrice: "0.80",
          minAmount: "1.50",
          feePercent: "2.5",
        },
      }),
    );
    expect(submitSpy).toHaveBeenCalledOnce();
  });
});
