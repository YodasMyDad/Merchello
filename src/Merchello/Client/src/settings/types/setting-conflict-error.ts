import type { StoreSettingConflictDto } from "@settings/types/setting-change.types.js";

/** A refused save that names the settings somebody else changed, with their current values. */
export class SettingConflictError extends Error {
  readonly settingConflicts: StoreSettingConflictDto[];

  constructor(message: string, settingConflicts: StoreSettingConflictDto[]) {
    super(message);
    this.name = "SettingConflictError";
    this.settingConflicts = settingConflicts;
  }
}
