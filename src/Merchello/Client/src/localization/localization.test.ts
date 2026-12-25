import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { manifests as localizationManifests } from "@localization/manifest.js";
import arDict from "@localization/ar.js";
import bsDict from "@localization/bs.js";
import csDict from "@localization/cs.js";
import cyDict from "@localization/cy.js";
import daDict from "@localization/da.js";
import deDict from "@localization/de.js";
import enDict from "@localization/en.js";
import enUsDict from "@localization/en-us.js";
import esDict from "@localization/es.js";
import frDict from "@localization/fr.js";
import heDict from "@localization/he.js";
import hrDict from "@localization/hr.js";
import itDict from "@localization/it.js";
import jaDict from "@localization/ja.js";
import koDict from "@localization/ko.js";
import nbDict from "@localization/nb.js";
import nlDict from "@localization/nl.js";
import plDict from "@localization/pl.js";
import ptDict from "@localization/pt.js";
import ptBrDict from "@localization/pt-br.js";
import roDict from "@localization/ro.js";
import ruDict from "@localization/ru.js";
import svDict from "@localization/sv.js";
import trDict from "@localization/tr.js";
import ukDict from "@localization/uk.js";
import viDict from "@localization/vi.js";
import zhDict from "@localization/zh.js";
import zhTwDict from "@localization/zh-tw.js";
import {
  getActiveBackofficeDirection,
  isRtlLanguage,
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

const EXPECTED_UMBRACO_CULTURES = [
  "ar",
  "bs",
  "cs",
  "cy",
  "da",
  "de",
  "en",
  "en-US",
  "es",
  "fr",
  "he",
  "hr",
  "it",
  "ja",
  "ko",
  "nb",
  "nl",
  "pl",
  "pt",
  "pt-BR",
  "ro",
  "ru",
  "sv",
  "tr",
  "uk",
  "vi",
  "zh",
  "zh-TW",
] as const;

const FULL_LANGUAGE_PACKS: ReadonlyArray<readonly [string, Record<string, Record<string, unknown>>]> = [
  ["ar", arDict as Record<string, Record<string, unknown>>],
  ["bs", bsDict as Record<string, Record<string, unknown>>],
  ["cs", csDict as Record<string, Record<string, unknown>>],
  ["cy", cyDict as Record<string, Record<string, unknown>>],
  ["da", daDict as Record<string, Record<string, unknown>>],
  ["de", deDict as Record<string, Record<string, unknown>>],
  ["es", esDict as Record<string, Record<string, unknown>>],
  ["fr", frDict as Record<string, Record<string, unknown>>],
  ["he", heDict as Record<string, Record<string, unknown>>],
  ["hr", hrDict as Record<string, Record<string, unknown>>],
  ["it", itDict as Record<string, Record<string, unknown>>],
  ["ja", jaDict as Record<string, Record<string, unknown>>],
  ["ko", koDict as Record<string, Record<string, unknown>>],
  ["nb", nbDict as Record<string, Record<string, unknown>>],
  ["nl", nlDict as Record<string, Record<string, unknown>>],
  ["pl", plDict as Record<string, Record<string, unknown>>],
  ["pt", ptDict as Record<string, Record<string, unknown>>],
  ["pt-BR", ptBrDict as Record<string, Record<string, unknown>>],
  ["ro", roDict as Record<string, Record<string, unknown>>],
  ["ru", ruDict as Record<string, Record<string, unknown>>],
  ["sv", svDict as Record<string, Record<string, unknown>>],
  ["tr", trDict as Record<string, Record<string, unknown>>],
  ["uk", ukDict as Record<string, Record<string, unknown>>],
  ["vi", viDict as Record<string, Record<string, unknown>>],
  ["zh", zhDict as Record<string, Record<string, unknown>>],
  ["zh-TW", zhTwDict as Record<string, Record<string, unknown>>],
];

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
  arFlat: Map<string, unknown>,
): LocalizationManagerLike {
  const enSet = Object.fromEntries(enFlat.entries());
  const localizations = new Map<string, Record<string, unknown>>([
    ["en", enSet],
    ["en-us", Object.fromEntries(enUsFlat.entries())],
    ["da", Object.fromEntries(daFlat.entries())],
    ["nl", Object.fromEntries(nlFlat.entries())],
    ["ar", Object.fromEntries(arFlat.entries())],
  ]);

  return {
    documentLanguage: "en-gb",
    documentDirection: "ltr",
    localizations,
    fallback: enSet,
  };
}

const SRC_ROOT = path.resolve(__dirname, "..");

describe("Backoffice localization parity and runtime resolution", () => {
  const enFlat = flattenDictionary(enDict as Record<string, Record<string, unknown>>);
  const enUsFlat = flattenDictionary(enUsDict as Record<string, Record<string, unknown>>);
  const flattenedPacks = FULL_LANGUAGE_PACKS.map(([code, dict]) => [code, flattenDictionary(dict)] as const);
  const daFlat = flattenedPacks.find(([c]) => c === "da")![1];
  const nlFlat = flattenedPacks.find(([c]) => c === "nl")![1];
  const arFlat = flattenedPacks.find(([c]) => c === "ar")![1];
  // Read once, before the tests: on a busy computer the disk is slow, and that is not what they check.
  const sources = collectFiles(SRC_ROOT, (p) => p.endsWith(".ts") && !p.endsWith(".test.ts")).map((file) => ({
    file,
    content: fs.readFileSync(file, "utf8"),
  }));

  afterEach(() => {
    setLocalizationManager(undefined);
    vi.useRealTimers();
  });

  it("registers all 28 Umbraco v17 Backoffice culture manifests", () => {
    const cultures = localizationManifests
      .filter((m) => m.type === "localization")
      .map((m) => (m as { meta?: { culture?: string } }).meta?.culture)
      .sort();

    expect(cultures).toEqual([...EXPECTED_UMBRACO_CULTURES].sort());
  });

  it("maintains 100% key parity, non-empty values, and placeholder parity across all 27 full languages", () => {
    const enKeys = [...enFlat.keys()];
    expect(enKeys.length).toBeGreaterThan(7000);

    const emptyEnKeys: string[] = [];
    const enPlaceholders = new Map<string, string>();
    for (const [key, value] of enFlat.entries()) {
      if (typeof value === "string" && value.trim().length === 0) {
        emptyEnKeys.push(`en:${key}`);
      }
      enPlaceholders.set(key, extractPlaceholders(value).join("|"));
    }
    expect(emptyEnKeys, "en keys must be non-empty").toEqual([]);

    for (const [lang, flat] of flattenedPacks) {
      expect(enKeys.filter((key) => !flat.has(key)), `${lang} must have every key of en`).toEqual([]);
      expect([...flat.keys()].filter((key) => !enFlat.has(key)), `${lang} must have no other keys than en`).toEqual([]);

      const emptyKeys: string[] = [];
      const placeholderMismatches: string[] = [];
      let translatedCount = 0;
      for (const [key, value] of flat.entries()) {
        if (typeof value !== "string" || value.trim().length === 0) {
          emptyKeys.push(`${lang}:${key}`);
        }
        const actualPlaceholders = extractPlaceholders(value).join("|");
        const expectedPlaceholders = enPlaceholders.get(key) ?? "";
        if (actualPlaceholders !== expectedPlaceholders) {
          placeholderMismatches.push(`${lang}:${key} (${actualPlaceholders} !== ${expectedPlaceholders})`);
        }
        if (value !== enFlat.get(key)) {
          translatedCount++;
        }
      }

      expect(emptyKeys, `${lang} must not have empty values`).toEqual([]);
      expect(placeholderMismatches, `${lang} placeholders must match en`).toEqual([]);
      // Every full language must genuinely translate the vast majority of keys
      expect(translatedCount, `${lang} must be genuinely translated`).toBeGreaterThan(Math.floor(enKeys.length * 0.9));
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
    expect(enFlat.get("actionCategories_merchelloReviews")).toBe("Reviews");
  });

  it("ensures every #key and {#key} referenced in manifest files resolves in en", () => {
    const manifestSources = sources.filter(({ file }) => /manifest.*\.ts$/i.test(path.basename(file)));
    expect(manifestSources.length).toBeGreaterThan(20);

    const missing: string[] = [];
    const tokenRegex = /(?:"|'|`|\{)#(\w+)/g;

    for (const { file, content } of manifestSources) {
      let match: RegExpExecArray | null;
      while ((match = tokenRegex.exec(content)) !== null) {
        const key = match[1];
        if (!enFlat.has(key)) {
          missing.push(`${path.relative(SRC_ROOT, file)}: #${key}`);
        }
      }
    }

    expect(missing).toEqual([]);
  });

  it("ensures every localizeTerm() key in source files resolves in en", () => {
    expect(sources.length).toBeGreaterThan(400);

    const missing: string[] = [];
    const callRegex = /localizeTerm\(\s*[^,]+,\s*["']([^"']+)["']/g;

    for (const { file, content } of sources) {
      let match: RegExpExecArray | null;
      while ((match = callRegex.exec(content)) !== null) {
        const key = match[1];
        if (!enFlat.has(key)) {
          missing.push(`${path.relative(SRC_ROOT, file)}: ${key}`);
        }
      }
    }

    expect(missing).toEqual([]);
  });

  it("resolves UK English, US English delta, Danish, Dutch, and Arabic dynamically via localization manager", () => {
    const manager = createTestManager(enFlat, enUsFlat, daFlat, nlFlat, arFlat);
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

    manager.documentLanguage = "ar";
    manager.documentDirection = "rtl";
    expect(localizeTerm(undefined, "merchello_orders", "Fallback")).toBe(arFlat.get("merchello_orders"));
    expect(getActiveBackofficeDirection()).toBe("rtl");
  });

  it("detects RTL languages and reads Backoffice document direction cleanly", () => {
    expect(isRtlLanguage("ar")).toBe(true);
    expect(isRtlLanguage("ar-SA")).toBe(true);
    expect(isRtlLanguage("he")).toBe(true);
    expect(isRtlLanguage("he-IL")).toBe(true);
    expect(isRtlLanguage("en")).toBe(false);
    expect(isRtlLanguage("da-DK")).toBe(false);
    expect(isRtlLanguage("nl-NL")).toBe(false);
    expect(isRtlLanguage("ja-JP")).toBe(false);

    const manager = createTestManager(enFlat, enUsFlat, daFlat, nlFlat, arFlat);
    setLocalizationManager(manager);
    expect(getActiveBackofficeDirection()).toBe("ltr");
    manager.documentDirection = "rtl";
    expect(getActiveBackofficeDirection()).toBe("rtl");
  });

  it("formats dates and item counts using the active Umbraco Backoffice culture", () => {
    const manager = createTestManager(enFlat, enUsFlat, daFlat, nlFlat, arFlat);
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
