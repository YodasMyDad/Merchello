import { beforeEach, describe, expect, it, vi } from "vitest";
import type { StoreModeValue } from "@setup/types/setup.types.js";

let currentMode: StoreModeValue = "simple";
const listeners = new Set<(settings: { storeMode: StoreModeValue }) => void>();

vi.mock("@umbraco-cms/backoffice/extension-registry", () => ({
  UmbConditionBase: class {
    config: unknown;
    permitted = false;
    constructor(_host: unknown, args: { config: unknown }) {
      this.config = args.config;
    }
    destroy(): void {}
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreMode: () => currentMode,
  getStoreSettings: () => Promise.resolve({ storeMode: currentMode }),
  subscribeStoreSettings: (listener: (settings: { storeMode: StoreModeValue }) => void) => {
    listeners.add(listener);
    return () => listeners.delete(listener);
  },
}));

import { MerchelloStoreModeCondition } from "@setup/conditions/store-mode.condition.js";

describe("MerchelloStoreModeCondition", () => {
  beforeEach(() => {
    currentMode = "simple";
    listeners.clear();
  });

  it("permits when current store mode matches config and updates reactively", () => {
    const simpleCond = new MerchelloStoreModeCondition({} as never, {
      host: {} as never,
      config: { alias: "Merchello.Condition.StoreMode", match: "simple" },
      onChange: vi.fn(),
    });
    const advancedCond = new MerchelloStoreModeCondition({} as never, {
      host: {} as never,
      config: { alias: "Merchello.Condition.StoreMode", match: "advanced" },
      onChange: vi.fn(),
    });

    expect(simpleCond.permitted).toBe(true);
    expect(advancedCond.permitted).toBe(false);

    currentMode = "advanced";
    listeners.forEach((listener) => listener({ storeMode: "advanced" }));

    expect(simpleCond.permitted).toBe(false);
    expect(advancedCond.permitted).toBe(true);

    simpleCond.destroy();
    advancedCond.destroy();
    expect(listeners.size).toBe(0);
  });
});
