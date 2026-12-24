/** Where the settings of a provider come from. Part of every provider settings response. */
export interface ProviderSettingsScopeDto {
  /** Whether this row is a store-specific override */
  isStoreOverride?: boolean;
  /** Whether this store inherits the global provider row */
  inheritsGlobal?: boolean;
  /** Whether this store uses the global settings, with or without an override of its own */
  usesGlobalConfiguration?: boolean;
  /** Whether there are global settings this store can use */
  hasGlobalConfiguration?: boolean;
  /** Names of the settings that are filled in globally. The values are never sent to a store. */
  globalConfigurationKeys?: string[];
  /** Labels of the required settings that this store's own set does not fill in */
  missingConfigurationFields?: string[];
  /** Whether the stored settings cannot be read, so they must be entered again */
  hasUnreadableConfiguration?: boolean;
  /** Whether the store runs on the provider's defaults although the global settings differ, and nobody has chosen yet */
  needsSettingsChoice?: boolean;
}
