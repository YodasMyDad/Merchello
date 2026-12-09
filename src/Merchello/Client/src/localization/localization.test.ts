import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { manifests as localizationManifests } from "@localization/manifest.js";
import enDict from "@localization/en.js";
import enUsDict from "@localization/en-us.js";
import daDict from "@localization/da.js";
import nlDict from "@localization/nl.js";
import {
  localizeStatusLabel,
  localizeString,
  localizeTerm,
  setLocalizationManager,
  type LocalizationManagerLike,
} from "@localization/utils/localize.js";
import {
  formatDateTime,
  formatItemCount,
  formatRelativeDate,
  formatShortDate,
} from "@shared/utils/formatting.js";

function flattenDictionary(
  dict: Record<string, Record<string, unknown>>,
): Map<string, unknown> {
  const map = new Map<string, unknown>();
  for (const [section, entries] of Object.entries(dict)) {
    if (!entries || typeof entries !== "object") continue;
    for (const [key, value] of Object.entries(entries)) {
      map.set(`${section}_${key}`, value);
    }
  }
  return map;
}

function extractPlaceholders(value: unknown): string[] {
  if (typeof value !== "string") return [];
  const matches = value.match(/(%\d+%|\{\d+\})/g) ?? [];
  return [...new Set(matches)].sort();
}

function collectFiles(dir: string, predicate: (filePath: string) => boolean): string[] {
  const results: string[] = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...collectFiles(fullPath, predicate));
    } else if (entry.isFile() && predicate(fullPath)) {
      results.push(fullPath);
    }
  }
  return results;
}

function createTestManager(
  enFlat: Map<string, unknown>,
  enUsFlat: Map<string, unknown>,
  daFlat: Map<string, unknown>,
  nlFlat: Map<string, unknown>,
): LocalizationManagerLike {
  const enSet = Object.fromEntries(enFlat.entries());
  const localizations = new Map<string, Record<string, unknown>>([
    ["en", enSet],
    ["en-us", Object.fromEntries(enUsFlat.entries())],
    ["da", Object.fromEntries(daFlat.entries())],
    ["nl", Object.fromEntries(nlFlat.entries())],
  ]);

  return {
    documentLanguage: "en-gb",
    localizations,
    fallback: enSet,
  };
}

const SRC_ROOT = path.resolve(__dirname, "..");

describe("Backoffice localization parity and runtime resolution", () => {
  const enFlat = flattenDictionary(enDict as Record<string, Record<string, unknown>>);
  const enUsFlat = flattenDictionary(enUsDict as Record<string, Record<string, unknown>>);
  const daFlat = flattenDictionary(daDict as Record<string, Record<string, unknown>>);
  const nlFlat = flattenDictionary(nlDict as Record<string, Record<string, unknown>>);

  afterEach(() => {
    setLocalizationManager(undefined);
    vi.useRealTimers();
  });

  it("registers Umbraco-aligned culture manifests for en (UK), en-US, da, and nl", () => {
    const cultures = localizationManifests
      .filter((m) => m.type === "localization")
      .map((m) => (m as { meta?: { culture?: string } }).meta?.culture);

    expect(cultures).toEqual(expect.arrayContaining(["en", "en-US", "da", "nl"]));
  });

  it("maintains 100% key parity and non-empty values between en, da, and nl", () => {
    const enKeys = [...enFlat.keys()].sort();
    const daKeys = [...daFlat.keys()].sort();
    const nlKeys = [...nlFlat.keys()].sort();

    expect(enKeys.length).toBeGreaterThan(100);
    expect(daKeys).toEqual(enKeys);
    expect(nlKeys).toEqual(enKeys);

    for (const [lang, map] of [
      ["en", enFlat],
      ["da", daFlat],
      ["nl", nlFlat],
    ] as const) {
      for (const [key, value] of map.entries()) {
        if (typeof value === "string") {
          expect(value.trim().length, `${lang}:${key} must be non-empty`).toBeGreaterThan(0);
        }
      }
    }
  });

  it("keeps en-US as a strict delta subset of en with matching placeholders", () => {
    expect(enUsFlat.size).toBeGreaterThan(0);

    for (const [key, value] of enUsFlat.entries()) {
      expect(enFlat.has(key), `en-US key "${key}" must exist in en`).toBe(true);
      if (typeof value === "string") {
        expect(value.trim().length, `en-US:${key} must be non-empty`).toBeGreaterThan(0);
      }
      expect(extractPlaceholders(value), `en-US:${key} placeholders must match en`).toEqual(
        extractPlaceholders(enFlat.get(key)),
      );
    }

    expect(enFlat.get("merchello_fulfilment")).toBe("Fulfilment");
    expect(enUsFlat.get("merchello_fulfilment")).toBe("Fulfillment");
    expect(enFlat.get("merchelloStatus_cancelled")).toBe("Cancelled");
    expect(enUsFlat.get("merchelloStatus_cancelled")).toBe("Canceled");
  });

  it("preserves identical %N% / {N} placeholders across en, da, and nl", () => {
    for (const [key, enVal] of enFlat.entries()) {
      const expected = extractPlaceholders(enVal);
      expect(extractPlaceholders(daFlat.get(key)), `da:${key} placeholders mismatch`).toEqual(
        expected,
      );
      expect(extractPlaceholders(nlFlat.get(key)), `nl:${key} placeholders mismatch`).toEqual(
        expected,
      );
    }
  });

  it("ensures every #key and {#key} referenced in manifest files resolves in en, da, and nl", () => {
    const manifestFiles = collectFiles(
      SRC_ROOT,
      (p) => /manifest.*\.ts$/i.test(path.basename(p)) && !p.endsWith(".test.ts"),
    );

    const missing: string[] = [];
    const tokenRegex = /(?:"|'|`|\{)#(\w+)/g;

    for (const file of manifestFiles) {
      const content = fs.readFileSync(file, "utf8");
      let match: RegExpExecArray | null;
      while ((match = tokenRegex.exec(content)) !== null) {
        const key = match[1];
        if (!enFlat.has(key) || !daFlat.has(key) || !nlFlat.has(key)) {
          missing.push(`${path.relative(SRC_ROOT, file)}: #${key}`);
        }
      }
    }

    expect(missing).toEqual([]);
  });

  it("ensures every localizeTerm() key in source files resolves in en, da, and nl", () => {
    const sourceFiles = collectFiles(
      SRC_ROOT,
      (p) => p.endsWith(".ts") && !p.endsWith(".test.ts"),
    );

    const missing: string[] = [];
    const callRegex = /localizeTerm\(\s*[^,]+,\s*["']([^"']+)["']/g;

    for (const file of sourceFiles) {
      const content = fs.readFileSync(file, "utf8");
      let match: RegExpExecArray | null;
      while ((match = callRegex.exec(content)) !== null) {
        const key = match[1];
        if (!enFlat.has(key) || !daFlat.has(key) || !nlFlat.has(key)) {
          missing.push(`${path.relative(SRC_ROOT, file)}: ${key}`);
        }
      }
    }

    expect(missing).toEqual([]);
  });

  it("resolves UK English, US English delta, Danish, and Dutch dynamically via localization manager", () => {
    const manager = createTestManager(enFlat, enUsFlat, daFlat, nlFlat);
    setLocalizationManager(manager);

    manager.documentLanguage = "en-gb";
    expect(localizeTerm(undefined, "merchello_fulfilment", "Fallback")).toBe("Fulfilment");
    expect(localizeStatusLabel(undefined, "Cancelled")).toBe("Cancelled");
    expect(localizeString(undefined, "#merchello_orders")).toBe("Orders");

    manager.documentLanguage = "en-us";
    expect(localizeTerm(undefined, "merchello_fulfilment", "Fallback")).toBe("Fulfillment");
    expect(localizeTerm(undefined, "merchello_orders", "Fallback")).toBe("Orders");
    expect(localizeStatusLabel(undefined, "Cancelled")).toBe("Canceled");

    manager.documentLanguage = "da-dk";
    expect(localizeTerm(undefined, "merchello_orders", "Fallback")).toBe("Ordrer");
    expect(localizeStatusLabel(undefined, "Paid")).toBe("Betalt");
    expect(localizeStatusLabel(undefined, "Custom Engraving")).toBe("Custom Engraving");

    manager.documentLanguage = "nl-nl";
    expect(localizeTerm(undefined, "merchello_orders", "Fallback")).toBe("Bestellingen");
    expect(localizeStatusLabel(undefined, "Paid")).toBe("Betaald");
    expect(localizeStatusLabel(undefined, "Custom Engraving")).toBe("Custom Engraving");
  });

  it("formats dates and item counts using the active Umbraco Backoffice culture", () => {
    const manager = createTestManager(enFlat, enUsFlat, daFlat, nlFlat);
    setLocalizationManager(manager);

    vi.useFakeTimers();
    vi.setSystemTime(new Date("2024-06-15T12:00:00Z"));

    manager.documentLanguage = "da-dk";
    expect(formatRelativeDate("2024-06-15T09:30:00Z")).toMatch(/^I dag kl\./);
    expect(formatDateTime("2024-06-15T10:30:00Z")).toContain("kl.");
    expect(formatShortDate("2024-06-15T10:30:00Z")).toMatch(/2024/);
    expect(formatItemCount(1)).toBe("1 vare");
    expect(formatItemCount(3)).toBe("3 varer");

    manager.documentLanguage = "nl-nl";
    expect(formatRelativeDate("2024-06-15T09:30:00Z")).toMatch(/^Vandaag om /);
    expect(formatDateTime("2024-06-15T10:30:00Z")).toContain("om");
    expect(formatItemCount(1)).toBe("1 artikel");
    expect(formatItemCount(3)).toBe("3 artikelen");
  });
});
