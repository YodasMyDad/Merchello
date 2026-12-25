/** One edited setting, with the value the user was looking at. */
export interface StoreSettingChangeDto {
  /** Path of the setting, for example "store.pricesIncludeTax". */
  field: string;
  value: unknown;
  /** Left out when the page did not know a value yet. */
  expectedValue?: unknown;
}

export interface ChangeStoreConfigurationDto {
  storeKey: string;
  changes: StoreSettingChangeDto[];
}

/** A setting that somebody else changed after the page loaded it. */
export interface StoreSettingConflictDto {
  field: string;
  expectedValue: unknown;
  currentValue: unknown;
}
