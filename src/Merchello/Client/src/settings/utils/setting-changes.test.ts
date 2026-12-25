import { describe, expect, it } from "vitest";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { acceptLiveSettings, buildSettingChanges, describeConflict } from "@settings/utils/setting-changes.js";

const loaded = {
  version: "1",
  storeKey: "default",
  store: { name: "UK", phone: null, isCurrencyLocked: false, lowStockThreshold: 5 },
  checkout: { orderTerms: { showCheckbox: false }, headerBackgroundImageKey: null },
  email: { socialLinks: [{ platform: "x", url: "https://x.example" }] },
};

describe("buildSettingChanges", () => {
  it("returns nothing when nothing was edited", () => {
    expect(buildSettingChanges(loaded, structuredClone(loaded))).toEqual([]);
  });

  it("returns only edited settings, at any depth, with the loaded value", () => {
    const current = structuredClone(loaded);
    current.store.lowStockThreshold = 9;
    current.checkout.orderTerms.showCheckbox = true;

    expect(buildSettingChanges(loaded, current)).toEqual([
      { field: "store.lowStockThreshold", value: 9, expectedValue: 5 },
      { field: "checkout.orderTerms.showCheckbox", value: true, expectedValue: false },
    ]);
  });

  it("treats an empty text and no value as equal, and sends a cleared value as null", () => {
    expect(buildSettingChanges(loaded, { store: { phone: "" } })).toEqual([]);
    expect(buildSettingChanges(loaded, { store: { name: undefined } })).toEqual([
      { field: "store.name", value: null, expectedValue: "UK" },
    ]);
  });

  it("sends a list as a whole and ignores the order of its keys", () => {
    expect(buildSettingChanges(loaded, { email: { socialLinks: [{ url: "https://x.example", platform: "x" }] } })).toEqual([]);
    expect(buildSettingChanges(loaded, { email: { socialLinks: [] } })).toEqual([
      { field: "email.socialLinks", value: [], expectedValue: loaded.email.socialLinks },
    ]);
  });

  it("leaves out values the server only reports", () => {
    expect(
      buildSettingChanges(loaded, { version: "2", storeKey: "b", store: { isCurrencyLocked: true } }),
    ).toEqual([]);
  });

  it("has no expected value for a setting the server did not send", () => {
    expect(buildSettingChanges(loaded, { returns: { days: 3 } })).toEqual([{ field: "returns.days", value: 3 }]);
  });
});

describe("acceptLiveSettings", () => {
  it("takes over only the refused settings", () => {
    const error = new SettingConflictError("Changed.", [
      { field: "store.name", expectedValue: "UK", currentValue: "Anna" },
      { field: "checkout.orderTerms.showCheckbox", expectedValue: false, currentValue: true },
    ]);

    const accepted = acceptLiveSettings(loaded, error);

    expect(accepted.store).toEqual({ ...loaded.store, name: "Anna" });
    expect(accepted.checkout.orderTerms.showCheckbox).toBe(true);
    expect(loaded.store.name).toBe("UK");
  });

  it("changes nothing for another error", () => {
    expect(acceptLiveSettings(loaded, new Error("Offline"))).toBe(loaded);
  });
});

describe("describeConflict", () => {
  it.each([
    ["store.lowStockThreshold", 5, 'Low stock threshold ("5")'],
    ["store.name", "Anna", 'Name ("Anna")'],
    ["store.pricesIncludeTax", true, "Prices include tax"],
    ["store.discountSelectionMode", 10, "Discount selection mode"],
    ["policies.termsContent", "<p>Terms</p>", "Terms content"],
    ["store.phone", null, "Phone"],
  ])("describes %s", (field, currentValue, expected) => {
    expect(describeConflict({ field, expectedValue: null, currentValue })).toBe(expected);
  });
});
