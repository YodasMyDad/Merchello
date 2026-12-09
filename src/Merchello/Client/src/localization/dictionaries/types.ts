import type { UmbLocalizationDictionary } from "@umbraco-cms/backoffice/localization-api";

export type LocalizationValue = string | ((...args: never[]) => string);

export type LocalizationSection = Record<string, LocalizationValue>;

/**
 * Enforces exact compile-time key parity for full language packs (e.g. `da`, `nl`)
 * against the canonical UK English (`en`) dictionary.
 */
export type DictionaryOf<T extends Record<string, LocalizationSection>> = {
  readonly [Section in keyof T]: {
    readonly [Key in keyof T[Section]]: T[Section][Key] extends (...args: infer P) => string
      ? (...args: P) => string
      : string;
  };
};

/**
 * Enforces strict subset validation for regional delta dictionaries (e.g. `en-US`)
 * so every override key is guaranteed to exist in the canonical `en` dictionary.
 */
export type PartialDictionaryOf<T extends Record<string, LocalizationSection>> = {
  readonly [Section in keyof T]?: {
    readonly [Key in keyof T[Section]]?: T[Section][Key] extends (...args: infer P) => string
      ? (...args: P) => string
      : string;
  };
};

/**
 * Merges multiple domain dictionary modules into a single Umbraco localization dictionary.
 */
export function composeLocalizationDictionary(
  ...modules: Array<Record<string, LocalizationSection | undefined>>
): UmbLocalizationDictionary {
  const merged: Record<string, Record<string, LocalizationValue>> = {};
  for (const mod of modules) {
    for (const [section, entries] of Object.entries(mod)) {
      if (!entries) continue;
      merged[section] = { ...(merged[section] ?? {}), ...entries };
    }
  }
  return merged as UmbLocalizationDictionary;
}
