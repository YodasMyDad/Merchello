import type { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export interface AutomateSelectOption {
  name: string;
  value: string;
  selected?: boolean;
  disabled?: boolean;
  group?: string;
}

export interface AutomatePickerItem {
  value: string;
  name: string;
  group?: string;
}

export interface BuildSelectOptionsParams {
  items: AutomatePickerItem[];
  currentValue?: string;
  allowEmpty: boolean;
  emptyLabel: string;
  placeholderLabel: string;
}

const DYNAMIC_BINDING_PATTERN = /\$\{[^}]+\}/;

/**
 * Returns true when a field value contains an Umbraco Automate dynamic binding expression (e.g. "${trigger.warehouseId}").
 */
export function isDynamicBindingValue(value: string | undefined): boolean {
  if (!value) {
    return false;
  }

  return DYNAMIC_BINDING_PATTERN.test(value);
}

/**
 * Reads a boolean option from a Umbraco property-editor config collection.
 */
export function readBooleanConfig(
  config: UmbPropertyEditorConfigCollection | undefined,
  alias: string,
  defaultValue: boolean
): boolean {
  const raw = config?.getValueByAlias<unknown>(alias);
  if (typeof raw === "boolean") {
    return raw;
  }

  if (typeof raw === "string") {
    const normalized = raw.trim().toLowerCase();
    if (normalized === "true" || normalized === "1") {
      return true;
    }

    if (normalized === "false" || normalized === "0") {
      return false;
    }
  }

  return defaultValue;
}

/**
 * Reads a non-empty string option from a Umbraco property-editor config collection.
 */
export function readStringConfig(
  config: UmbPropertyEditorConfigCollection | undefined,
  alias: string,
  defaultValue: string
): string {
  const raw = config?.getValueByAlias<unknown>(alias);
  if (typeof raw === "string" && raw.trim().length > 0) {
    return raw.trim();
  }

  return defaultValue;
}

/**
 * Normalizes a picker value (trimmed string or empty string).
 */
export function normalizePickerValue(value: unknown): string {
  if (typeof value === "string") {
    return value.trim();
  }

  if (Array.isArray(value) && value.length > 0 && typeof value[0] === "string") {
    return value[0].trim();
  }

  return "";
}

/**
 * Builds UUI select options while preserving unknown GUIDs/keys or dynamic "${...}" bindings
 * so saved automation configurations are never silently cleared.
 */
export function buildSelectOptions(params: BuildSelectOptionsParams): AutomateSelectOption[] {
  const selectedValue = normalizePickerValue(params.currentValue);
  const options: AutomateSelectOption[] = [];

  options.push({
    name: params.allowEmpty ? params.emptyLabel : params.placeholderLabel,
    value: "",
    selected: selectedValue.length === 0,
  });

  let matchedExisting = selectedValue.length === 0;

  for (const item of params.items) {
    const isSelected =
      selectedValue.length > 0 &&
      item.value.toLowerCase() === selectedValue.toLowerCase();

    if (isSelected) {
      matchedExisting = true;
    }

    options.push({
      name: item.name,
      value: item.value,
      group: item.group,
      selected: isSelected,
    });
  }

  if (!matchedExisting && selectedValue.length > 0) {
    const label = isDynamicBindingValue(selectedValue)
      ? (lookupLocalizedTerm("merchelloAutomate_expressionValue", selectedValue) ??
        `Expression: ${selectedValue}`)
      : (lookupLocalizedTerm("merchelloAutomate_savedValue", selectedValue) ??
        `Saved value (${selectedValue})`);

    options.push({
      name: label,
      value: selectedValue,
      selected: true,
    });
  }

  return options;
}
