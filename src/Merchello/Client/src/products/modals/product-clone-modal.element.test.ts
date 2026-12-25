import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const cloneProductMock = vi.fn();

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
    cloneProduct: (...args: unknown[]) => cloneProductMock(...args),
  },
}));

if (typeof HTMLElement !== "undefined") {
  HTMLElement.prototype.attachInternals = function () {
    return {
      setFormValue: () => {},
      setValidity: () => {},
      checkValidity: () => true,
      reportValidity: () => true,
      validity: { valid: true },
      validationMessage: "",
    } as unknown as ElementInternals;
  };
}

import { MerchelloProductCloneModalElement } from "@products/modals/product-clone-modal.element.js";

describe("Phase 8: product clone modal", () => {
  beforeEach(() => {
    cloneProductMock.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("prefills copy name, renders accessible uui-toggle label & draft behavior note, and submits via DOM controls", async () => {
    cloneProductMock.mockResolvedValue({
      data: { id: "cloned-1", rootName: "Runner Shoe V2" },
    });

    const el = new MerchelloProductCloneModalElement();
    const submitSpy = vi.fn();
    el.modalContext = { submit: submitSpy, reject: vi.fn() } as unknown as typeof el.modalContext;
    el.data = {
      productRootId: "root-1",
      productName: "Runner Shoe",
      isDigitalProduct: false,
    };

    document.body.appendChild(el);
    await el.updateComplete;

    const nameInput = el.shadowRoot?.querySelector("#clone-name") as HTMLElement & { value: string };
    expect(nameInput.value).toBe("Runner Shoe (Copy)");

    // UUI toggle must provide an accessible label attribute (P2-03)
    const resetToggle = el.shadowRoot?.querySelector("uui-toggle") as HTMLElement & { checked: boolean };
    expect(resetToggle.getAttribute("label")).toBe("Reset Stock to Zero");
    expect(resetToggle.checked).toBe(true);

    // Clone behavior info notice summarizes Draft creation and copied fields (P3-04)
    expect(el.shadowRoot?.querySelector(".clone-info-note")?.textContent).toContain("Draft");
    expect(el.shadowRoot?.querySelector(".clone-info-note")?.textContent).toContain("translations are not copied");

    // Blank name fails validation without hitting API
    nameInput.value = "   ";
    nameInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    const submitBtn = el.shadowRoot?.querySelector('uui-button[label="Clone Product"]') as HTMLElement;
    submitBtn.click();
    await el.updateComplete;
    expect(cloneProductMock).not.toHaveBeenCalled();
    expect(el.shadowRoot?.querySelector(".error-banner")).toBeTruthy();

    // Valid submit via form submission (Enter key / button)
    nameInput.value = "Runner Shoe V2";
    nameInput.dispatchEvent(new Event("input", { bubbles: true }));
    const suffixInput = el.shadowRoot?.querySelector("#clone-sku-suffix") as HTMLElement & { value: string };
    suffixInput.value = "-V2";
    suffixInput.dispatchEvent(new Event("input", { bubbles: true }));
    resetToggle.checked = false;
    resetToggle.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;

    const form = el.shadowRoot?.querySelector("#clone-product-form") as HTMLFormElement;
    form.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(cloneProductMock).toHaveBeenCalledWith("root-1", {
      newRootName: "Runner Shoe V2",
      skuSuffix: "-V2",
      zeroStock: false,
      copyMedia: true,
      copyCollections: true,
      copyTags: true,
      copyFilters: true,
      copyPackages: true,
    });
    expect(submitSpy).toHaveBeenCalledTimes(1);
    expect(el.value).toEqual({
      isCloned: true,
      clonedProductId: "cloned-1",
      clonedProductName: "Runner Shoe V2",
    });
  });
});
