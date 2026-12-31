import { describe, expect, it } from "vitest";
import { MerchelloProductDetailElement } from "@products/components/product-detail.element.js";
import type { ProductRootDetailDto } from "@products/types/product.types.js";

interface ProductTabInternals {
  _product: ProductRootDetailDto | null;
  _activePath: string;
  _formData: { isDigitalProduct?: boolean };
  _getActiveTab(): string;
}

function makeProduct(variantCount: number, isDigitalProduct = false): ProductRootDetailDto {
  return {
    id: "prod-1",
    isDigitalProduct,
    variants: Array.from({ length: variantCount }, (_, i) => ({ id: `v-${i + 1}` })),
    productOptions: [],
  } as unknown as ProductRootDetailDto;
}

describe("product detail tab route fallback", () => {
  it.each([
    ["tab/basic-info", "details"],
    ["tab/stock", "details"],
    ["tab/variants", "variants"],
    ["tab/details", "details"],
  ])("multi-variant product at %s resolves to %s", (path, expected) => {
    const el = new MerchelloProductDetailElement() as unknown as ProductTabInternals;
    el._product = makeProduct(3, false);
    el._formData = { isDigitalProduct: false };
    el._activePath = path;

    expect(el._getActiveTab()).toBe(expected);
  });

  it.each([
    ["tab/basic-info", "basic-info"],
    ["tab/stock", "stock"],
    ["tab/shipping", "shipping"],
    ["tab/variants", "details"],
  ])("single-variant physical product at %s resolves to %s", (path, expected) => {
    const el = new MerchelloProductDetailElement() as unknown as ProductTabInternals;
    el._product = makeProduct(1, false);
    el._formData = { isDigitalProduct: false };
    el._activePath = path;

    expect(el._getActiveTab()).toBe(expected);
  });

  it.each([
    ["tab/shipping", "details"],
    ["tab/stock", "details"],
    ["tab/basic-info", "basic-info"],
  ])("single-variant digital product at %s resolves to %s", (path, expected) => {
    const el = new MerchelloProductDetailElement() as unknown as ProductTabInternals;
    el._product = makeProduct(1, true);
    el._formData = { isDigitalProduct: true };
    el._activePath = path;

    expect(el._getActiveTab()).toBe(expected);
  });
});
