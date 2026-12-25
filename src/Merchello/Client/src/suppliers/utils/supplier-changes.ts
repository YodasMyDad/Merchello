import type { SupplierDirectProfileDto, UpdateSupplierDto } from "@suppliers/types/suppliers.types.js";

/** What the supplier window shows. An empty text means "no value". */
export interface SupplierFormValues {
  name: string;
  code: string;
  contactName: string;
  contactEmail: string;
  contactPhone: string;
  fulfilmentProviderConfigurationId: string;
  /** Undefined when the supplier does not use Supplier Direct. */
  supplierDirectProfile?: SupplierDirectProfileDto;
}

const textFields = ["name", "code", "contactName", "contactEmail", "contactPhone"] as const;

/**
 * Builds a save request with only what the user edited, so a colleague's change to another field is kept. A cleared
 * field is sent as an empty text: the server leaves a field alone that is not sent.
 */
export function buildSupplierChanges(loaded: SupplierFormValues, current: SupplierFormValues): UpdateSupplierDto {
  const changes: UpdateSupplierDto = {};
  for (const field of textFields) {
    if (current[field] !== loaded[field]) changes[field] = current[field];
  }

  const hasNewProvider = current.fulfilmentProviderConfigurationId !== loaded.fulfilmentProviderConfigurationId;
  if (hasNewProvider) {
    if (current.fulfilmentProviderConfigurationId) {
      changes.fulfilmentProviderConfigurationId = current.fulfilmentProviderConfigurationId;
    } else {
      changes.shouldClearFulfilmentProviderId = true;
    }
  }

  if (current.supplierDirectProfile) {
    if (
      hasNewProvider ||
      JSON.stringify(current.supplierDirectProfile) !== JSON.stringify(loaded.supplierDirectProfile)
    ) {
      changes.supplierDirectProfile = current.supplierDirectProfile;
    }
  } else if (hasNewProvider) {
    changes.shouldClearSupplierDirectProfile = true;
  }

  return changes;
}
