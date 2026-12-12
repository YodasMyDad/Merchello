import { describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
    updated(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({ strings, values }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    repeat: () => null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
    property: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/lit-element", () => {
  class TestUmbLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
    updated(): void {}
    consumeContext(): void {}
  }
  return { UmbLitElement: TestUmbLitElement };
});

vi.mock("@umbraco-cms/backoffice/validation", () => ({
  UMB_VALIDATION_EMPTY_LOCALIZATION_KEY: "empty",
  // Simulates Umbraco 17 UmbFormControlMixin calling `this.value = defaultValue` inside super()
  // BEFORE subclass private fields (#foo) are initialized.
  UmbFormControlMixin: (Base: new (...args: any[]) => HTMLElement, defaultValue: unknown) =>
    class extends Base {
      #value: unknown;
      constructor(...args: any[]) {
        super(...args);
        this.value = defaultValue;
      }
      get value(): unknown {
        return this.#value;
      }
      set value(val: unknown) {
        this.#value = val;
      }
      addValidator(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/event", () => ({
  UmbChangeEvent: class extends Event {
    constructor() {
      super("change");
    }
  },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: "UMB_MODAL_MANAGER_CONTEXT",
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/sorter", () => ({
  UmbSorterController: class {
    disable(): void {}
    enable(): void {}
    setModel(): void {}
  },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {},
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencySymbol: () => "$",
  getStoreSettings: vi.fn().mockResolvedValue({}),
}));

vi.mock("@shared/components/product-image.element.js", () => ({}));

import { MerchelloPropertyEditorUiCollectionPickerElement } from "@property-editors/collection-picker/property-editor-ui-collection-picker.element.js";
import { MerchelloPropertyEditorUiFilterGroupPickerElement } from "@property-editors/filter-group-picker/property-editor-ui-filter-group-picker.element.js";
import { MerchelloPropertyEditorUiFilterValuePickerElement } from "@property-editors/filter-value-picker/property-editor-ui-filter-value-picker.element.js";
import { MerchelloPropertyEditorUiProductPickerElement } from "@property-editors/product-picker/property-editor-ui-product-picker.element.js";
import { MerchelloPropertyEditorUiProductTypePickerElement } from "@property-editors/product-type-picker/property-editor-ui-product-type-picker.element.js";

describe("S13-09 CMS property editor pickers tolerate super() invoking set value before subclass field init", () => {
  it("constructs all 5 picker elements without throwing private-field TypeError", () => {
    expect(() => new MerchelloPropertyEditorUiCollectionPickerElement()).not.toThrow();
    expect(() => new MerchelloPropertyEditorUiFilterGroupPickerElement()).not.toThrow();
    expect(() => new MerchelloPropertyEditorUiFilterValuePickerElement()).not.toThrow();
    expect(() => new MerchelloPropertyEditorUiProductPickerElement()).not.toThrow();
    expect(() => new MerchelloPropertyEditorUiProductTypePickerElement()).not.toThrow();
  });
});
