import { describe, expect, it } from "vitest";
import type { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import {
  buildSelectOptions,
  isDynamicBindingValue,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";
import { manifests } from "@automate/manifest.js";

function createConfig(map: Record<string, unknown>): UmbPropertyEditorConfigCollection {
  return {
    getValueByAlias: <T>(alias: string) => map[alias] as T,
  } as unknown as UmbPropertyEditorConfigCollection;
}

describe("Automate picker options utilities", () => {
  it("detects Umbraco Automate ${...} dynamic binding expressions", () => {
    expect(isDynamicBindingValue("${trigger.warehouseId}")).toBe(true);
    expect(isDynamicBindingValue("prefix-${steps.getOrder.warehouseId}")).toBe(true);
    expect(isDynamicBindingValue("550e8400-e29b-41d4-a716-446655440000")).toBe(false);
    expect(isDynamicBindingValue("")).toBe(false);
    expect(isDynamicBindingValue(undefined)).toBe(false);
  });

  it("reads boolean and string config values with defaults", () => {
    const config = createConfig({
      allowEmpty: true,
      manualOnly: "true",
      disabledFlag: "false",
      emptyLabel: "  Any warehouse  ",
    });

    expect(readBooleanConfig(config, "allowEmpty", false)).toBe(true);
    expect(readBooleanConfig(config, "manualOnly", false)).toBe(true);
    expect(readBooleanConfig(config, "disabledFlag", true)).toBe(false);
    expect(readBooleanConfig(config, "missing", true)).toBe(true);
    expect(readStringConfig(config, "emptyLabel", "Default")).toBe("Any warehouse");
    expect(readStringConfig(config, "missing", "Default")).toBe("Default");
  });

  it("normalizes string and single-element array picker values", () => {
    expect(normalizePickerValue("  abc-123  ")).toBe("abc-123");
    expect(normalizePickerValue(["  xyz-789  "])).toBe("xyz-789");
    expect(normalizePickerValue(undefined)).toBe("");
    expect(normalizePickerValue(42)).toBe("");
  });

  it("matches selected GUID case-insensitively and preserves unknown or binding values", () => {
    const baseItems = [
      { value: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", name: "Main Warehouse" },
      { value: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", name: "EU Warehouse" },
    ];

    const matched = buildSelectOptions({
      items: baseItems,
      currentValue: "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA",
      allowEmpty: true,
      emptyLabel: "Any warehouse",
      placeholderLabel: "Select a warehouse...",
    });
    expect(matched).toHaveLength(3);
    expect(matched[0].name).toBe("Any warehouse");
    expect(matched[0].selected).toBe(false);
    expect(matched[1].selected).toBe(true);

    const bindingPreserved = buildSelectOptions({
      items: baseItems,
      currentValue: "${trigger.warehouseId}",
      allowEmpty: false,
      emptyLabel: "Any warehouse",
      placeholderLabel: "Select a warehouse...",
    });
    expect(bindingPreserved).toHaveLength(4);
    expect(bindingPreserved[3]).toEqual({
      name: "Expression: ${trigger.warehouseId}",
      value: "${trigger.warehouseId}",
      selected: true,
    });

    const deletedPreserved = buildSelectOptions({
      items: baseItems,
      currentValue: "cccccccc-cccc-cccc-cccc-cccccccccccc",
      allowEmpty: false,
      emptyLabel: "Any warehouse",
      placeholderLabel: "Select a warehouse...",
    });
    expect(deletedPreserved).toHaveLength(4);
    expect(deletedPreserved[3].name).toContain("Saved value");
    expect(deletedPreserved[3].selected).toBe(true);
  });

  it("registers all expected propertyEditorUi and modal aliases", () => {
    const propertyEditors = manifests.filter((m) => m.type === "propertyEditorUi");
    const modals = manifests.filter((m) => m.type === "modal");

    expect(propertyEditors.map((m) => m.alias)).toEqual([
      "Merchello.PropertyEditorUi.WarehousePicker",
      "Merchello.PropertyEditorUi.CustomerSegmentPicker",
      "Merchello.PropertyEditorUi.ProductFeedPicker",
      "Merchello.PropertyEditorUi.ServerSideActionPicker",
      "Merchello.PropertyEditorUi.StorePicker",
      "Merchello.PropertyEditorUi.ProductRootPicker",
      "Merchello.PropertyEditorUi.CustomerPicker",
      "Merchello.PropertyEditorUi.SupplierPicker",
      "Merchello.PropertyEditorUi.DiscountPicker",
      "Merchello.PropertyEditorUi.InvoicePicker",
      "Merchello.PropertyEditorUi.OrderPicker",
      "Merchello.PropertyEditorUi.DraftOrderPicker",
      "Merchello.PropertyEditorUi.SubscriptionPicker",
      "Merchello.PropertyEditorUi.PaymentPicker",
      "Merchello.PropertyEditorUi.ShipmentPicker",
      "Merchello.PropertyEditorUi.OrderCustomStatusPicker",
      "Merchello.PropertyEditorUi.PaymentProviderPicker",
      "Merchello.PropertyEditorUi.FulfilmentProviderPicker",
      "Merchello.PropertyEditorUi.ExchangeRateProviderPicker",
      "Merchello.PropertyEditorUi.CurrencyPicker",
      "Merchello.PropertyEditorUi.CustomerTagPicker",
    ]);

    for (const manifest of propertyEditors) {
      expect(manifest.meta.group).toBe("Merchello");
      expect(manifest.meta.propertyEditorSchemaAlias).toBe("Umbraco.Plain.String");
    }

    expect(modals.map((m) => m.alias)).toEqual([
      "Merchello.DiscountPicker.Modal",
      "Merchello.InvoicePicker.Modal",
      "Merchello.OrderPicker.Modal",
      "Merchello.DraftOrderPicker.Modal",
      "Merchello.SubscriptionPicker.Modal",
      "Merchello.PaymentPicker.Modal",
      "Merchello.ShipmentPicker.Modal",
    ]);
  });
});
