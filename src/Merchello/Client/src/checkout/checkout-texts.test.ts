import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import english from "../../../../Merchello.Core/Localization/Resources/checkout.en.json";

const CHECKOUT_ROOT = __dirname;

describe("checkout texts", () => {
  // The .NET tests check that every language has the same keys as English.
  it("finds every key that the checkout asks for in the English texts", () => {
    const missing = new Set<string>();
    let found = 0;
    for (const file of readdirSync(CHECKOUT_ROOT, { recursive: true, encoding: "utf8" })) {
      if (!file.endsWith(".ts") || file.endsWith(".test.ts")) {
        continue;
      }
      for (const [, key] of readFileSync(join(CHECKOUT_ROOT, file), "utf8").matchAll(/["'`](checkout\.[A-Za-z0-9_.]+)["'`]/g)) {
        found++;
        if (!(key in english)) {
          missing.add(`${key} (${file})`);
        }
      }
    }

    expect(found).toBeGreaterThan(200);
    expect([...missing]).toEqual([]);
  });
});
