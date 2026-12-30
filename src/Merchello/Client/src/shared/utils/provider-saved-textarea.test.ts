import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "@umbraco-cms/backoffice/external/lit";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));
vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      consumeContext(): void {}
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
    UMB_MODAL_MANAGER_CONTEXT: Symbol("modals"),
    UMB_CONFIRM_MODAL: Symbol("confirm"),
  };
});
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: {} }));

import { MerchelloAddressLookupProviderConfigModalElement } from "@address-lookup-providers/modals/address-lookup-provider-config-modal.element.js";
import { MerchelloExchangeRateProviderConfigModalElement } from "@exchange-rate-providers/modals/exchange-rate-provider-config-modal.element.js";
import { MerchelloFulfilmentProviderConfigModalElement } from "@fulfilment-providers/modals/fulfilment-provider-config-modal.element.js";
import { MerchelloPaymentProviderConfigModalElement } from "@payment-providers/modals/payment-provider-config-modal.element.js";
import { MerchelloShippingProviderConfigModalElement } from "@shipping/modals/shipping-provider-config-modal.element.js";
import { MerchelloTaxProviderConfigModalElement } from "@tax/modals/tax-provider-config-modal.element.js";

interface FieldRenderer {
  _renderField: (field: Record<string, unknown>) => unknown;
}

const PLACEHOLDER = "-----BEGIN PRIVATE KEY-----";

describe.each([
  ["address look-up", () => new MerchelloAddressLookupProviderConfigModalElement()],
  ["exchange rate", () => new MerchelloExchangeRateProviderConfigModalElement()],
  ["fulfilment", () => new MerchelloFulfilmentProviderConfigModalElement()],
  ["payment", () => new MerchelloPaymentProviderConfigModalElement()],
  ["shipping", () => new MerchelloShippingProviderConfigModalElement()],
  ["tax", () => new MerchelloTaxProviderConfigModalElement()],
])("a private key in the %s provider dialog", (_name, create) => {
  function show(savedKeys: string[], values: Record<string, string> = {}, isSensitive = true): HTMLElement {
    const field = {
      key: "privateKey",
      label: "Private Key (PEM)",
      description: "The key of your account",
      fieldType: "Textarea",
      isRequired: true,
      isSensitive,
      placeholder: PLACEHOLDER,
    };
    const dialog = create();
    Object.assign(dialog, { _fields: [field], _savedSecretKeys: new Set(savedKeys), _values: values });
    const container = document.createElement("div");
    document.body.append(container);
    render((dialog as unknown as FieldRenderer)._renderField(field), container);
    return container;
  }

  /** What staff read about the field: its text, or the description that the property layout shows. */
  const textOf = (container: HTMLElement): string =>
    `${container.textContent} ${container.querySelector("umb-property-layout")?.getAttribute("description") ?? ""}`;
  const inputOf = (container: HTMLElement): Element => container.querySelector("uui-textarea")!;

  afterEach(() => document.body.replaceChildren());

  it("is shown as saved, and need not be entered again", () => {
    const container = show(["privateKey"]);

    expect(textOf(container)).toContain("Saved securely");
    expect(textOf(container)).toContain("The key of your account");
    expect(inputOf(container).getAttribute("placeholder")).toBe("Leave blank to keep existing secret");
    expect(inputOf(container).hasAttribute("required")).toBe(false);
    expect(container.querySelector("umb-property-layout[mandatory]")).toBeNull();
  });

  it("is required while none is saved", () => {
    const container = show([]);

    expect(textOf(container)).not.toContain("Saved securely");
    expect(inputOf(container).getAttribute("placeholder")).toBe(PLACEHOLDER);
    expect(inputOf(container).hasAttribute("required")).toBe(true);
  });

  it("is no longer called saved once a new one is typed", () => {
    expect(textOf(show(["privateKey"], { privateKey: "new key" }))).not.toContain("Saved securely");
  });

  it("does not change a field that is no secret", () => {
    const container = show([], { privateKey: "text" }, false);

    expect(textOf(container)).not.toMatch(/Saved securely|encrypted/);
    expect(inputOf(container).hasAttribute("required")).toBe(true);
  });
});
