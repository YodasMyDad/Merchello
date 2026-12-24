import type { StoreSettingChangeDto, StoreSettingConflictDto } from "@settings/types/setting-change.types.js";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";

/**
 * Builds a save request with only what the user edited. A settings page can stay open while a colleague changes other
 * settings, so sending every loaded value back would undo that work.
 */

type JsonObject = Record<string, unknown>;

/** Settings the server only reports. */
const READ_ONLY_FIELDS = new Set([
  "version",
  "storeKey",
  "store.logoUrl",
  "store.isCurrencyLocked",
  "store.storeMode",
  "store.defaultWarehouseId",
  "store.setupCompleted",
  "checkout.headerBackgroundImageUrl",
]);

function isObject(value: unknown): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** An empty text box and a value that was never set are the same to the user. */
function toComparable(value: unknown): unknown {
  if (value === undefined || value === "") return null;
  if (Array.isArray(value)) return value.map(toComparable);
  if (!isObject(value)) return value;
  return Object.fromEntries(
    Object.keys(value)
      .sort()
      .map((key) => [key, toComparable(value[key])]),
  );
}

export function isSameSetting(left: unknown, right: unknown): boolean {
  return JSON.stringify(toComparable(left)) === JSON.stringify(toComparable(right));
}

/** Settings in `current` that differ from the loaded ones. A list counts as one setting. */
export function buildSettingChanges(
  loaded: object,
  current: object,
  readOnlyFields: ReadonlySet<string> = READ_ONLY_FIELDS,
): StoreSettingChangeDto[] {
  const collect = (before: JsonObject, after: JsonObject, parentPath: string): StoreSettingChangeDto[] =>
    Object.entries(after).flatMap(([key, value]): StoreSettingChangeDto[] => {
      const field = `${parentPath}${key}`;
      const previous = before[key];
      if (readOnlyFields.has(field) || isSameSetting(value, previous)) return [];
      if (isObject(value)) return collect(isObject(previous) ? previous : {}, value, `${field}.`);
      return [{ field, value: value ?? null, ...(previous === undefined ? {} : { expectedValue: previous }) }];
    });

  return collect(loaded as JsonObject, current as JsonObject, "");
}

/**
 * After a refused save, takes over the current values that the error showed to the user, so that saving again confirms
 * the user's own values. All other settings stay as loaded, so the server still refuses them when they are out of date.
 */
export function acceptLiveSettings<T extends object>(loaded: T, error: Error): T {
  if (!(error instanceof SettingConflictError)) return loaded;

  return error.settingConflicts.reduce(
    (settings, conflict) => withValue(settings as JsonObject, conflict.field.split("."), conflict.currentValue) as T,
    loaded,
  );
}

function withValue(target: JsonObject, [key, ...rest]: string[], value: unknown): JsonObject {
  const child = target[key];
  return { ...target, [key]: rest.length === 0 ? value : withValue(isObject(child) ? child : {}, rest, value) };
}

/** Names a refused setting for the user, with its current value when that is short and readable. */
export function describeConflict(conflict: StoreSettingConflictDto): string {
  const name = (conflict.field.split(".").pop() ?? conflict.field)
    .replace(/([a-z0-9])([A-Z])/g, (_match, end: string, start: string) => `${end} ${start.toLowerCase()}`)
    .replace(/^./, (first) => first.toUpperCase());
  const { currentValue } = conflict;
  // Page content and media keys are long, and a choice is sent as a number that means nothing to the user
  const isReadable =
    (typeof currentValue === "string" && /^[^<]{1,60}$/.test(currentValue) && !/Key$/.test(conflict.field)) ||
    (typeof currentValue === "number" && !/(Mode|Source|System|Type|Sort|Trigger)$/.test(conflict.field));
  return isReadable ? `${name} ("${String(currentValue)}")` : name;
}
