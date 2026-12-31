export interface CountryGroupPreset {
  id: string;
  labelKey: string;
  defaultLabel: string;
  codes: readonly string[];
}

/**
 * Curated geographic presets for multi-country selection in warehouse service regions
 * and flat-rate shipping destination pricing.
 * Always intersected with the modal's available country list before applying.
 */
export const COUNTRY_GROUP_PRESETS: readonly CountryGroupPreset[] = [
  {
    id: "eu",
    labelKey: "merchelloShipping_presetEu27",
    defaultLabel: "EU (27)",
    codes: [
      "AT", "BE", "BG", "CY", "CZ", "DE", "DK", "EE", "ES",
      "FI", "FR", "GR", "HR", "HU", "IE", "IT", "LT", "LU",
      "LV", "MT", "NL", "PL", "PT", "RO", "SE", "SI", "SK",
    ],
  },
  {
    id: "europe-non-eu",
    labelKey: "merchelloShipping_presetEuropeNonEu",
    defaultLabel: "Europe (Non-EU)",
    codes: [
      "AD", "AL", "BA", "CH", "FO", "GB", "GG", "GI", "IM",
      "IS", "JE", "LI", "MC", "MD", "ME", "MK", "NO", "RS",
      "SM", "UA", "VA", "XK",
    ],
  },
  {
    id: "uk-crown",
    labelKey: "merchelloShipping_presetUkAndIslands",
    defaultLabel: "UK & Islands",
    codes: ["GB", "GG", "JE", "IM"],
  },
  {
    id: "north-america",
    labelKey: "merchelloShipping_presetNorthAmerica",
    defaultLabel: "North America",
    codes: ["US", "CA", "MX"],
  },
  {
    id: "oceania",
    labelKey: "merchelloShipping_presetOceania",
    defaultLabel: "Oceania",
    codes: ["AU", "NZ"],
  },
];

/**
 * Returns the subset of codes in a preset that exist in the provided available country list.
 */
export function getMatchingPresetCodes(
  preset: CountryGroupPreset,
  availableCountryCodes: ReadonlySet<string>,
): string[] {
  return preset.codes.filter((code) => availableCountryCodes.has(code.toUpperCase()));
}

/**
 * Formats a destination code/region using a loaded country-name map so Backoffice tables
 * display readable country names (e.g. "United Kingdom (GB)" or "CA, United States (US)").
 */
export function formatCountryRegionDisplay(
  countryCode: string,
  regionCode: string | null | undefined,
  countryNameByCode: ReadonlyMap<string, string>,
  worldwideLabel: string,
  fallbackDisplay?: string | null,
): string {
  const normalizedCountry = (countryCode || "").trim().toUpperCase();
  if (normalizedCountry === "*") {
    return worldwideLabel;
  }

  const countryName = countryNameByCode.get(normalizedCountry);
  const normalizedRegion = regionCode?.trim().toUpperCase();

  if (countryName) {
    return normalizedRegion
      ? `${normalizedRegion}, ${countryName} (${normalizedCountry})`
      : `${countryName} (${normalizedCountry})`;
  }

  if (fallbackDisplay && fallbackDisplay.trim().length > 0) {
    return fallbackDisplay;
  }

  return normalizedRegion ? `${normalizedRegion}, ${normalizedCountry}` : normalizedCountry;
}
