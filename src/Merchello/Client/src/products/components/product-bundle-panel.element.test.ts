import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const { api, peek } = vi.hoisted(() => ({
  api: { getProductBundleConfig: vi.fn(), saveProductBundleConfig: vi.fn() },
  peek: vi.fn(),
}));

// The real thing, so that a test sees what staff see
vi.mock("@umbraco-cms/backoffice/external/lit", async () => ({
  ...(await import("lit")),
  ...(await import("lit/decorators.js")),
}));
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(_token: symbol, callback: (context: unknown) => void): void {
        callback({ peek });
      }
    },
}));
vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("modal"),
  UmbModalToken: class {},
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));

import { MerchelloProductBundlePanelElement } from "@products/components/product-bundle-panel.element.js";

const bundle = (productId: string, part: string, hiddenComponentCount = 0): object => ({
  productId,
  isBundle: true,
  fulfilmentMode: 1,
  computedComponentCogs: 5,
  hiddenComponentCount,
  components: [{ componentProductId: `${part}-id`, componentName: part, componentSku: part.toUpperCase(), quantity: 2, isOptional: false }],
});

describe("product bundle panel", () => {
  let panel: MerchelloProductBundlePanelElement;

  beforeEach(() => {
    vi.resetAllMocks();
    api.saveProductBundleConfig.mockImplementation((productId: string) => Promise.resolve({ data: bundle(productId, "Mug") }));
    panel = new MerchelloProductBundlePanelElement();
    panel.canWrite = true;
    panel.variants = [
      { id: "small", name: "Small" },
      { id: "large", name: "Large" },
    ];
  });

  afterEach(() => panel.remove());

  const text = (): string => panel.shadowRoot!.textContent!.replace(/\s+/g, " ");
  const button = (label: string): HTMLElement | null => panel.shadowRoot!.querySelector(`uui-button[label="${label}"]`);
  const openAsync = async (productId: string): Promise<void> => {
    panel.productId = productId;
    document.body.append(panel);
    await settleAsync();
  };
  const settleAsync = async (): Promise<void> => {
    await new Promise((resolve) => setTimeout(resolve));
    await panel.updateComplete;
  };
  const chooseAsync = async (variant: string): Promise<void> => {
    const select = panel.shadowRoot!.querySelector("uui-select") as HTMLElement & { value: string };
    select.value = variant;
    select.dispatchEvent(new Event("change"));
    await settleAsync();
  };

  it("does not pretend that a product is no bundle when it cannot be loaded", async () => {
    api.getProductBundleConfig.mockResolvedValueOnce({ error: new Error("The site is restarting.") });
    await openAsync("small");

    expect(text()).toContain("The site is restarting.");
    expect(button("Save Bundle Configuration")).toBeNull();
    expect(panel.shadowRoot!.querySelector("uui-toggle")).toBeNull();

    api.getProductBundleConfig.mockResolvedValueOnce({ data: bundle("small", "Mug") });
    button("Retry")!.click();
    await settleAsync();

    expect(text()).toContain("Mug");
    expect(text()).not.toContain("The site is restarting.");
    button("Save Bundle Configuration")!.click();
    await settleAsync();
    expect(api.saveProductBundleConfig).toHaveBeenCalledTimes(1);
  });

  it("does not offer the parts of one variant for another variant that cannot be loaded", async () => {
    api.getProductBundleConfig.mockResolvedValueOnce({ data: bundle("small", "Mug") });
    await openAsync("small");
    expect(text()).toContain("Mug");

    api.getProductBundleConfig.mockResolvedValueOnce({ error: new Error("The site is restarting.") });
    await chooseAsync("large");

    expect(text()).toContain("The site is restarting.");
    expect(text()).not.toContain("Mug");
    expect(button("Save Bundle Configuration")).toBeNull();
    expect(api.saveProductBundleConfig).not.toHaveBeenCalled();
  });

  it("keeps the parts of the new variant when a save of the previous one ends later", async () => {
    let finishSave: (answer: object) => void = () => {};
    api.getProductBundleConfig.mockImplementation((id: string) => Promise.resolve({ data: bundle(id, id === "small" ? "Mug" : "Plate") }));
    api.saveProductBundleConfig.mockReturnValueOnce(new Promise((resolve) => (finishSave = resolve)));
    await openAsync("small");
    button("Save Bundle Configuration")!.click();
    await chooseAsync("large");

    finishSave({ data: bundle("small", "Mug") });
    await settleAsync();

    expect(text()).toContain("Plate");
    expect(text()).not.toContain("Mug");
  });

  it("says that the bundle has parts that this store does not list", async () => {
    api.getProductBundleConfig.mockResolvedValueOnce({ data: bundle("small", "Mug", 2) });
    await openAsync("small");

    expect(text()).toContain("Parts that this store does not list: 2.");
  });

  it("says nothing about other parts when there are none", async () => {
    api.getProductBundleConfig.mockResolvedValueOnce({ data: bundle("small", "Mug") });
    await openAsync("small");

    expect(text()).not.toContain("does not list");
  });
});
