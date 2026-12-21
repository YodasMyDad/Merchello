import type { AddressDto, SavedCustomerAddressDto } from "../types/checkout.types.js";

const normalise = (value: string | null | undefined): string => (value ?? "").trim().toLowerCase();

/**
 * Finds the saved address the form currently holds, so the saved-address picker can show the address in use
 * and falls back to its prompt as soon as the customer edits a line by hand.
 */
export function findMatchingSavedAddressId(savedAddresses: SavedCustomerAddressDto[], address: AddressDto): string {
  if (!normalise(address.addressOne)) {
    return "";
  }

  const match = savedAddresses.find(
    (saved) =>
      normalise(saved.addressOne) === normalise(address.addressOne) &&
      normalise(saved.addressTwo) === normalise(address.addressTwo) &&
      normalise(saved.townCity) === normalise(address.townCity) &&
      normalise(saved.postalCode) === normalise(address.postalCode) &&
      (!normalise(saved.countryCode) || normalise(saved.countryCode) === normalise(address.countryCode)),
  );
  return match?.id ?? "";
}
