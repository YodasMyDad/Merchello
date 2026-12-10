import type { AddressDto } from "../types/checkout.types.js";
import type { CheckoutTranslator } from "./formatting.js";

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
  options: { requirePhone: boolean; requireRegion: boolean; t?: CheckoutTranslator },
): Record<string, string> {
  const t = options.t ?? defaultTranslate;
  const errors: Record<string, string> = {};

  if (!address.countryCode?.trim()) {
    errors[`${prefix}.countryCode`] = t("checkout.countryRequired", "Please select a country.");
  }
  if (!address.name?.trim()) {
    errors[`${prefix}.name`] = t("checkout.fullNameRequired", "Full name is required.");
  }
  if (!address.addressOne?.trim()) {
    errors[`${prefix}.addressOne`] = t("checkout.streetAddressRequired", "Street address is required.");
  }
  if (!address.townCity?.trim()) {
    errors[`${prefix}.townCity`] = t("checkout.cityRequired", "City is required.");
  }
  if (options.requireRegion && !address.regionCode?.trim() && !address.countyState?.trim()) {
    errors[`${prefix}.regionCode`] = t("checkout.regionRequired", "State or region is required.");
  }
  if (isPostalCodeRequired(address.countryCode) && !address.postalCode?.trim()) {
    errors[`${prefix}.postalCode`] = t("checkout.postalCodeRequired", "Postal code is required.");
  }
  if (options.requirePhone && !address.phone?.trim()) {
    errors[`${prefix}.phone`] = t("checkout.phoneRequired", "Phone number is required.");
  } else if (address.phone?.trim() && !isValidPhone(address.phone)) {
    errors[`${prefix}.phone`] = t("checkout.invalidPhone", "Please enter a valid phone number.");
  }

  return errors;
}

export function hasCompleteAddress(
  address: AddressDto,
  requirePhone: boolean,
): boolean {
  const postalOk = !isPostalCodeRequired(address.countryCode) || Boolean(address.postalCode?.trim());
  const baseComplete = Boolean(
    address.countryCode?.trim() &&
      address.name?.trim() &&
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
