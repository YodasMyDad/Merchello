import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_PRODUCTS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { ProductRootDetailDto, ProductVariantDto, RichTextEditorValue } from "@products/types/product.types.js";
import type { ElementTypeDto } from "@products/types/element-type.types.js";
import type { MerchelloFieldChangeResult } from "@shared/types/workspace-ai-bridge.types.js";
import { MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS } from "@products/contexts/products-workspace.context.js";
import type {
  UaiEntityAdapterApi,
  UaiPersistResult,
  UaiSerializedEntity,
  UaiSerializedProperty,
  UaiValueChange,
  UaiValueChangeResult,
} from "@ai/types/uai-entity-adapter.types.js";

interface ProductWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getIsNew?(): boolean;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveProduct?(): boolean;
  getData?(): ProductRootDetailDto | undefined;
  getDraftVariant?(): Partial<ProductVariantDto> | undefined;
  getActiveVariantId?(): string | undefined;
  getElementType?(): ElementTypeDto | null;
  getElementPropertyValues?(): Record<string, unknown>;
  applyFieldChange?(path: string, value: unknown): Promise<MerchelloFieldChangeResult>;
  requestSubmit?(): Promise<void>;
}

function extractDescriptionMarkup(description: string | null | undefined): string {
  if (!description) return "";
  try {
    const parsed = JSON.parse(description) as Partial<RichTextEditorValue>;
    if (typeof parsed?.markup === "string") {
      return parsed.markup;
    }
  } catch {
    // Plain HTML / text fallback
  }
  return description;
}

/**
 * Umbraco.AI entity adapter for Merchello products.
 * Enables native Contextual Copilot awareness, Umbraco.AI Prompt variable injection,
 * live staged field editing (including TipTap descriptions, SEO, and Element Type
 * custom properties), and workspace persistence.
 */
export class MerchelloProductAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_PRODUCTS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as ProductWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_PRODUCTS_ENTITY_TYPE &&
      typeof ctx?.hasActiveProduct === "function" &&
      ctx.hasActiveProduct() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as ProductWorkspaceContextLike | undefined;
    return ctx?.getName?.() || ctx?.getData?.()?.rootName || "Untitled Product";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as ProductWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-box";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as ProductWorkspaceContextLike;
    const product = ctx.getData?.();
    const isNew = ctx.getIsNew?.() === true;
    const unique = isNew ? "new" : (product?.id || ctx.getUnique?.() || "new");
    const name = this.getName(ctx);
    const elementType = ctx.getElementType?.() ?? null;
    const elementPropertyValues = ctx.getElementPropertyValues?.() ?? product?.elementProperties ?? {};
    const draftVariant = ctx.getDraftVariant?.();

    const singleVariant =
      product && product.variants.length === 1
        ? { ...product.variants[0], ...(draftVariant ?? {}) }
        : undefined;

    const properties: UaiSerializedProperty[] = [
      {
        alias: "rootName",
        label: "Product Name",
        editorAlias: "Umbraco.TextBox",
        value: product?.rootName ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "description",
        label: "Description",
        editorAlias: "Umbraco.RichText",
        value: extractDescriptionMarkup(product?.description),
        culture: null,
        segment: null,
      },
      {
        alias: "rootUrl",
        label: "Product URL",
        editorAlias: "Umbraco.TextBox",
        value: product?.rootUrl ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "pageTitle",
        label: "Page Title",
        editorAlias: "Umbraco.TextBox",
        value: product?.pageTitle ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "metaDescription",
        label: "Meta Description",
        editorAlias: "Umbraco.TextArea",
        value: product?.metaDescription ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "canonicalUrl",
        label: "Canonical URL",
        editorAlias: "Umbraco.TextBox",
        value: product?.canonicalUrl ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "noIndex",
        label: "Hide from Search Engines",
        editorAlias: "Umbraco.TrueFalse",
        value: product?.noIndex ?? false,
        culture: null,
        segment: null,
      },
      {
        alias: "shoppingFeedBrand",
        label: "Brand",
        editorAlias: "Umbraco.TextBox",
        value: product?.shoppingFeedBrand ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "shoppingFeedCondition",
        label: "Condition",
        editorAlias: "Umbraco.TextBox",
        value: product?.shoppingFeedCondition ?? "new",
        culture: null,
        segment: null,
      },
      {
        alias: "googleShoppingFeedCategory",
        label: "Shopping Category",
        editorAlias: "Umbraco.TextBox",
        value: product?.googleShoppingFeedCategory ?? "",
        culture: null,
        segment: null,
      },
      {
        alias: "isDigitalProduct",
        label: "Digital Product",
        editorAlias: "Umbraco.TrueFalse",
        value: product?.isDigitalProduct ?? false,
        culture: null,
        segment: null,
      },
    ];

    if (singleVariant) {
      properties.push(
        {
          alias: "sku",
          label: "SKU",
          editorAlias: "Umbraco.TextBox",
          value: singleVariant.sku ?? "",
          culture: null,
          segment: null,
        },
        {
          alias: "price",
          label: "Price",
          editorAlias: "Umbraco.Decimal",
          value: singleVariant.price,
          culture: null,
          segment: null,
        },
        {
          alias: "onSale",
          label: "On Sale",
          editorAlias: "Umbraco.TrueFalse",
          value: singleVariant.onSale ?? false,
          culture: null,
          segment: null,
        },
      );
    }

    if (elementType) {
      for (const prop of elementType.properties) {
        properties.push({
          alias: prop.alias,
          label: prop.name,
          editorAlias: prop.propertyEditorUiAlias,
          value: elementPropertyValues[prop.alias] ?? null,
          culture: null,
          segment: null,
        });
      }
    }

    return {
      entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        contentType: product?.elementTypeAlias || MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS,
        properties,
        productType: product?.productTypeName ?? null,
        taxGroup: product?.taxGroupName ?? null,
        isDigitalProduct: product?.isDigitalProduct ?? false,
        aggregateStockStatus: product?.aggregateStockStatus ?? null,
        activeVariantId: ctx.getActiveVariantId?.() ?? null,
        options: (product?.productOptions ?? []).map((opt) => ({
          name: opt.name,
          alias: opt.alias,
          isVariant: opt.isVariant,
          isMultiSelect: opt.isMultiSelect,
          values: opt.values.map((v) => ({
            name: v.name,
            priceAdjustment: v.priceAdjustment,
            skuSuffix: v.skuSuffix,
          })),
        })),
        variants: (product?.variants ?? []).map((v) => ({
          id: v.id,
          name: v.name,
          sku: v.sku,
          price: v.price,
          onSale: v.onSale,
          previousPrice: v.previousPrice,
          availableForPurchase: v.availableForPurchase,
          totalStock: v.totalStock,
          totalReservedStock: v.totalReservedStock,
          stockStatus: v.stockStatus,
          default: v.default,
        })),
      },
    };
  }

  async applyValueChange(workspaceContext: unknown, change: UaiValueChange): Promise<UaiValueChangeResult> {
    const ctx = workspaceContext as ProductWorkspaceContextLike | undefined;
    if (typeof ctx?.applyFieldChange !== "function") {
      return { success: false, error: "Product workspace does not support staged edits." };
    }
    return await ctx.applyFieldChange(change.path, change.value);
  }

  async save(workspaceContext: unknown): Promise<UaiPersistResult> {
    const ctx = workspaceContext as ProductWorkspaceContextLike | undefined;
    if (typeof ctx?.requestSubmit !== "function") {
      return { success: false, error: "Product workspace does not support save." };
    }
    try {
      await ctx.requestSubmit();
      return { success: true };
    } catch (error) {
      return {
        success: false,
        error: error instanceof Error ? error.message : "Failed to save product.",
      };
    }
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloProductAiEntityAdapter as api };
export default MerchelloProductAiEntityAdapter;
