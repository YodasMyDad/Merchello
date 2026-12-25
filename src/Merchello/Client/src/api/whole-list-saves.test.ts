// @vitest-environment node

import { readdirSync, readFileSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { MerchelloApi, setApiConfig } from "@api/merchello-api.js";

/**
 * A PUT on these addresses replaces the whole list or all settings, and so undoes what a colleague saved after the page
 * was loaded. It is there for integrations. Our own pages send only changes, with PATCH.
 */
const wholeListAddresses = [
  /\/settings\/store-configuration$/,
  /\/stores\/[^/]+$/,
  /\/stores\/[^/]+\/(domains|catalog|warehouses)$/,
  /\/products\/[^/]+\/(stores|filters|selling-plans)$/,
  /\/orders\/[^/]+\/tags$/,
];

const sourceRoots = ["../../src", "../../public", "../../../../Merchello.ActionExamples/Client/src"].map((path) =>
  join(dirname(fileURLToPath(import.meta.url)), path),
);

const argumentsToTry = [
  ["id", "id", "id", "id"],
  [{}],
  [{ query: "id" }],
  [{ reportType: "id", format: "id", startDate: "2026-01-01", endDate: "2026-01-02" }],
];

type ApiMethod = (...args: unknown[]) => unknown;

const sent: string[] = [];

beforeEach(() => {
  sent.length = 0;
  setApiConfig({ token: async () => "token", baseUrl: "", credentials: "same-origin" });
  vi.stubGlobal(
    "fetch",
    vi.fn(async (url: string, init?: RequestInit) => {
      sent.push(`${init?.method ?? "GET"} ${url.split("?")[0]}`);
      return new Response("{}", { headers: { "content-type": "application/json" } });
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

it("no call of the Backoffice client replaces a whole list, or all settings", async () => {
  const withoutRequest: string[] = [];
  for (const [name, method] of Object.entries(MerchelloApi)) {
    const before = sent.length;
    for (const args of argumentsToTry) {
      if (sent.length > before) break;
      try {
        await (method as ApiMethod)(...args);
      } catch {
        // Not the arguments this call needs. Reported below when none of them are.
      }
    }
    if (sent.length === before) withoutRequest.push(name);
  }

  expect(withoutRequest, "These calls sent no request. Add arguments that work for them to argumentsToTry.").toEqual([]);
  expect(sent.some((request) => request.startsWith("PUT "))).toBe(true);
  expect(sent).toContain("PATCH /umbraco/api/v1/settings/store-configuration");
  expect(
    sent.filter((request) => request.startsWith("PUT ") && wholeListAddresses.some((address) => address.test(request))),
  ).toEqual([]);
}, 30_000);

it("no other code of the Backoffice sends PUT requests, so the check above sees all of them", () => {
  const files = sourceRoots.flatMap((root) =>
    readdirSync(root, { recursive: true, withFileTypes: true })
      .filter((entry) => entry.isFile() && /(?<!\.test)\.(ts|js)$/.test(entry.name))
      .map((entry) => join(entry.parentPath, entry.name)),
  );

  expect(
    files
      .filter((file) => /\bPUT\b/.test(readFileSync(file, "utf8")))
      .map((file) => relative(sourceRoots[0], file).replace(/\\/g, "/"))
      // For shoppers, on the storefront API
      .filter((file) => !file.startsWith("storefront-widgets/")),
  ).toEqual(["api/merchello-api.ts"]);
}, 30_000);
