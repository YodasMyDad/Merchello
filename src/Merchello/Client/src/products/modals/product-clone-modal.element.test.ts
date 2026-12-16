import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const cloneProductMock = vi.fn();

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

  it("prefills copy name, validates blank name, and submits clone payload", async () => {
    cloneProductMock.mockResolvedValue({
      data: { id: "cloned-1", rootName: "Runner Shoe (Copy)" },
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

    const access = el as unknown as {
      _newRootName: string;
      _skuSuffix: string;
      _zeroStock: boolean;
      _copyTags: boolean;
      _errorMessage: string | null;
      _handleClone(): Promise<void>;
    };

    expect(access._newRootName).toBe("Runner Shoe (Copy)");
    expect(access._zeroStock).toBe(true);

    // Blank name fails validation without hitting API
    access._newRootName = "   ";
    await access._handleClone();
    expect(cloneProductMock).not.toHaveBeenCalled();
    expect(access._errorMessage).toBeTruthy();

    // Valid submit
    access._newRootName = "Runner Shoe V2";
    access._skuSuffix = "-V2";
    access._zeroStock = false;
    access._copyTags = true;
    await access._handleClone();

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
      clonedProductName: "Runner Shoe (Copy)",
    });
  });
});
