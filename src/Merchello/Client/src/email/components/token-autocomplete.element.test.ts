import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    updateComplete = Promise.resolve();
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    property: () => (_proto: unknown, _key: string) => {},
    state: () => (_proto: unknown, _key: string) => {},
    query: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) => base,
}));

import { MerchelloTokenAutocompleteElement } from "@email/components/token-autocomplete.element.js";
import type { TokenInfoDto } from "@email/types/email.types.js";

const SAMPLE_TOKENS: TokenInfoDto[] = [
  {
    path: "invoice.invoiceNumber",
    displayName: "Invoice Number",
    description: null,
    dataType: "string",
  },
  {
    path: "invoice.billingAddress.email",
    displayName: "Billing Email",
    description: null,
    dataType: "string",
  },
];

describe("merchello-token-autocomplete", () => {
  it("replaces an existing token without duplicating closing braces", () => {
    const el = new MerchelloTokenAutocompleteElement();
    el.tokens = SAMPLE_TOKENS;
    el.value = "Order #{{invoice.inv}} Confirmed";
    const dispatched: string[] = [];
    el.addEventListener("value-changed", (e) => {
      dispatched.push((e as CustomEvent<{ value: string }>).detail.value);
    });

    // Cursor sits right after "invoice.inv" (index 20)
    (el as unknown as { _cursorPosition: number })._cursorPosition = 20;
    (el as unknown as { _selectToken: (t: TokenInfoDto) => void })._selectToken(SAMPLE_TOKENS[0]);

    expect(el.value).toBe("Order #{{invoice.invoiceNumber}} Confirmed");
    expect(dispatched).toEqual(["Order #{{invoice.invoiceNumber}} Confirmed"]);
  });

  it("ignores token selection when disabled", () => {
    const el = new MerchelloTokenAutocompleteElement();
    el.tokens = SAMPLE_TOKENS;
    el.value = "{{inv";
    el.disabled = true;

    (el as unknown as { _cursorPosition: number })._cursorPosition = 5;
    (el as unknown as { _selectToken: (t: TokenInfoDto) => void })._selectToken(SAMPLE_TOKENS[0]);

    expect(el.value).toBe("{{inv");
  });
});
