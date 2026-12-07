/**
 * Backend ProviderSettingsMaskingHelper returns this literal mask for persisted secrets
 * and preserves the stored secret when blank or masked is submitted back on update.
 */
export const MASKED_PROVIDER_SECRET = "********";

export function isMaskedProviderSecret(value: string | null | undefined): boolean {
  return value === MASKED_PROVIDER_SECRET;
}
