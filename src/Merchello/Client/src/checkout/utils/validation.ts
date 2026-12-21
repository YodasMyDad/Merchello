import type { AddressDto } from "../types/checkout.types.js";
import { getPostalCodeLabel, getRegionLabel, type CheckoutTranslator } from "./formatting.js";

const defaultTranslate: CheckoutTranslator = (_key, fallback) => fallback;

export const MIN_POSTAL_CODE_LENGTH = 3;

const EMAIL_PATTERN = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
const PHONE_PATTERN = /^\+?[\d\s\-()]*\d[\d\s\-()]*$/;

/**
 * ISO 3166-1 alpha-2 countries where postal codes are optional or not used
 * (aligned with CheckoutValidator.PostalCodeOptionalCountries).
 */
export const POSTAL_CODE_OPTIONAL_COUNTRIES: ReadonlySet<string> = new Set([
  "AE", "AG", "AO", "AW", "BF", "BI", "BJ", "BO", "BQ", "BS", "BW", "BZ",
  "CD", "CF", "CG", "CI", "CM", "CW", "DJ", "DM", "ER", "FJ", "GA", "GD",
  "GH", "GM", "GQ", "GY", "HK", "IE", "JM", "KI", "KM", "KN", "KP", "KW",
  "LC", "LY", "ML", "MO", "MR", "MS", "MU", "MW", "NR", "NU", "PA", "QA",
  "RW", "SB", "SC", "SL", "SO", "SR", "ST", "SX", "SY", "TD", "TG", "TK",
  "TL", "TO", "TT", "TV", "UG", "VU", "YE", "ZW",
]);

export function isPostalCodeRequired(countryCode: string | null | undefined): boolean {
  if (!countryCode?.trim()) {
    return true;
  }
  return !POSTAL_CODE_OPTIONAL_COUNTRIES.has(countryCode.trim().toUpperCase());
}

export function isValidPhone(phone: string | null | undefined): boolean {
  if (!phone) {
    return false;
  }
  return PHONE_PATTERN.test(phone.trim());
}

export function isValidEmail(email: string | null | undefined): boolean {
  if (!email) {
    return false;
  }
  return EMAIL_PATTERN.test(email.trim());
}

export function createEmptyAddress(countryCode = "", regionCode = ""): AddressDto {
  return {
    name: "",
    company: "",
    addressOne: "",
    addressTwo: "",
    townCity: "",
    countyState: "",
    regionCode,
    postalCode: "",
    country: "",
    countryCode,
    phone: "",
  };
}

export function mergeAddressDto(
  source: Partial<AddressDto> | null | undefined,
  fallbackCountryCode = "",
  fallbackRegionCode = "",
): AddressDto {
  const base = createEmptyAddress(fallbackCountryCode, fallbackRegionCode);
  if (!source) {
    return base;
  }

  const countryCode = (source.countryCode || fallbackCountryCode || "").toUpperCase();
  const sameCountryAsFallback =
    !source.countryCode || source.countryCode.toUpperCase() === fallbackCountryCode.toUpperCase();

  return {
    name: source.name ?? "",
    company: source.company ?? "",
    addressOne: source.addressOne ?? "",
    addressTwo: source.addressTwo ?? "",
    townCity: source.townCity ?? "",
    countyState: source.countyState ?? "",
    regionCode: source.regionCode ?? (sameCountryAsFallback ? fallbackRegionCode : ""),
    postalCode: source.postalCode ?? "",
    country: source.country ?? "",
    countryCode,
    email: source.email,
    phone: source.phone ?? "",
  };
}

export function validateAddressFields(
  prefix: "shipping" | "billing",
  address: AddressDto,
  options: { requirePhone: boolean; requireRegion: boolean; requireCompany?: boolean; t?: CheckoutTranslator },
): Record<string, string> {
  const t = options.t ?? defaultTranslate;
  const errors: Record<string, string> = {};

  if (!address.countryCode?.trim()) {
    errors[`${prefix}.countryCode`] = t("checkout.countryRequired", "Please select a country.");
  }
  if (!address.name?.trim()) {
    errors[`${prefix}.name`] = t("checkout.fullNameRequired", "Full name is required.");
  }
  if (options.requireCompany && !address.company?.trim()) {
    errors[`${prefix}.company`] = t("checkout.companyRequired", "Company is required.");
  }
  if (!address.addressOne?.trim()) {
    errors[`${prefix}.addressOne`] = t("checkout.streetAddressRequired", "Street address is required.");
  }
  if (!address.townCity?.trim()) {
    errors[`${prefix}.townCity`] = t("checkout.cityRequired", "City is required.");
  }
  // Region and postal messages name the field exactly as it is labelled for the selected country
  // (County / State / Province, Postcode / ZIP code / Eircode) so the error never contradicts the label.
  if (options.requireRegion && !address.regionCode?.trim() && !address.countyState?.trim()) {
    errors[`${prefix}.regionCode`] = t(
      "checkout.fieldRequired",
      "{0} is required.",
      getRegionLabel(address.countryCode, t),
    );
  }
  if (isPostalCodeRequired(address.countryCode) && !address.postalCode?.trim()) {
    errors[`${prefix}.postalCode`] = t(
      "checkout.fieldRequired",
      "{0} is required.",
      getPostalCodeLabel(address.countryCode, t),
    );
  }
  if (options.requirePhone && !address.phone?.trim()) {
    errors[`${prefix}.phone`] = t("checkout.phoneRequired", "Phone number is required.");
  } else if (address.phone?.trim() && !isValidPhone(address.phone)) {
    errors[`${prefix}.phone`] = t("checkout.invalidPhone", "Please enter a valid phone number.");
  }

  return errors;
}

/**
 * Validates one address field in isolation (used for on-blur validation of fields the shopper has edited).
 * Returns the error message, or undefined when the field is valid.
 */
export function validateSingleAddressField(
  prefix: "shipping" | "billing",
  field: keyof AddressDto,
  address: AddressDto,
  options: { requirePhone: boolean; requireRegion: boolean; requireCompany?: boolean; t?: CheckoutTranslator },
): string | undefined {
  const errorField = field === "countyState" ? "regionCode" : field;
  return validateAddressFields(prefix, address, options)[`${prefix}.${errorField}`];
}

export function hasCompleteAddress(
  address: AddressDto,
  requirePhone: boolean,
  requireCompany = false,
): boolean {
  const postalOk = !isPostalCodeRequired(address.countryCode) || Boolean(address.postalCode?.trim());
  const baseComplete = Boolean(
    address.countryCode?.trim() &&
      address.name?.trim() &&
      (!requireCompany || address.company?.trim()) &&
      address.addressOne?.trim() &&
      address.townCity?.trim() &&
      postalOk,
  );
  if (!baseComplete) {
    return false;
  }
  if (requirePhone && !address.phone?.trim()) {
    return false;
  }
  if (address.phone?.trim() && !isValidPhone(address.phone)) {
    return false;
  }
  return true;
}
