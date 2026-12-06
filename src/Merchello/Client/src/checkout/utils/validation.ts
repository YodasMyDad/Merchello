import type { AddressDto } from "../types/checkout.types.js";

export const MIN_POSTAL_CODE_LENGTH = 3;

const EMAIL_PATTERN = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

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
  options: { requirePhone: boolean; requireRegion: boolean },
): Record<string, string> {
  const errors: Record<string, string> = {};

  if (!address.countryCode?.trim()) {
    errors[`${prefix}.countryCode`] = "Please select a country.";
  }
  if (!address.name?.trim()) {
    errors[`${prefix}.name`] = "Full name is required.";
  }
  if (!address.addressOne?.trim()) {
    errors[`${prefix}.addressOne`] = "Street address is required.";
  }
  if (!address.townCity?.trim()) {
    errors[`${prefix}.townCity`] = "City is required.";
  }
  if (options.requireRegion && !address.regionCode?.trim() && !address.countyState?.trim()) {
    errors[`${prefix}.regionCode`] = "State or region is required.";
  }
  if (!address.postalCode?.trim()) {
    errors[`${prefix}.postalCode`] = "Postal code is required.";
  }
  if (options.requirePhone && !address.phone?.trim()) {
    errors[`${prefix}.phone`] = "Phone number is required.";
  }

  return errors;
}

export function hasCompleteAddress(
  address: AddressDto,
  requirePhone: boolean,
): boolean {
  const baseComplete = Boolean(
    address.countryCode?.trim() &&
      address.name?.trim() &&
      address.addressOne?.trim() &&
      address.townCity?.trim() &&
      address.postalCode?.trim(),
  );
  if (!baseComplete) {
    return false;
  }
  return !requirePhone || Boolean(address.phone?.trim());
}
