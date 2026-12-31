import { beforeEach, describe, expect, it, vi } from "vitest";

const changeShippingExclusions = vi.fn();

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: { changeShippingExclusions: (...args: unknown[]) => changeShippingExclusions(...args) },
}));

import { saveShippingExclusionChanges } from "@products/utils/shipping-exclusions.js";

describe("saveShippingExclusionChanges", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    changeShippingExclusions.mockResolvedValue({});
  });

  it("sends nothing when no option was toggled", async () => {
    expect(await saveShippingExclusionChanges("p", new Map())).toBeNull();
    expect(changeShippingExclusions).not.toHaveBeenCalled();
  });

  it("sends only the toggled options, in one request", async () => {
    const changes = new Map([["express", true], ["standard", false]]);

    expect(await saveShippingExclusionChanges("p", changes)).toBeNull();

    expect(changeShippingExclusions.mock.calls).toEqual([
      ["p", { excludeShippingOptionIds: ["express"], allowShippingOptionIds: ["standard"] }],
    ]);
  });

  it("limits the change to one variant", async () => {
    await saveShippingExclusionChanges("p", new Map([["express", true]]), "v");

    expect(changeShippingExclusions.mock.calls).toEqual([
      ["p", { variantId: "v", excludeShippingOptionIds: ["express"], allowShippingOptionIds: [] }],
    ]);
  });

  it("returns the error", async () => {
    const error = new Error("Product not found");
    changeShippingExclusions.mockResolvedValue({ error });

    expect(await saveShippingExclusionChanges("p", new Map([["express", true]]))).toBe(error);
  });
});
