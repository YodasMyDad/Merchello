import { describe, expect, it, vi } from "vitest";
import { firstValueFrom } from "@umbraco-cms/backoffice/external/rxjs";

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbContextBase: class {
    constructor(_host: unknown, _token?: unknown) {}
    provideContext(): void {}
    consumeContext(): void {}
  },
}));

vi.mock("@umbraco-cms/backoffice/entity", () => ({
  UmbEntityContext: class {
    entityType?: string;
    unique?: string | null;
    setEntityType(entityType: string): void {
      this.entityType = entityType;
    }
    setUnique(unique: string | null): void {
      this.unique = unique;
    }
  },
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: { toString: () => "UmbWorkspaceContext" },
  UmbWorkspaceRouteManager: class {
    routes: unknown[] = [];
    setRoutes(routes: unknown[]): void {
      this.routes = routes;
    }
  },
}));

vi.mock("@tree/services/tree-expansion.controller.js", () => ({
  MerchelloTreeExpansionController: class {
    constructor(_host: unknown, _entityType: string, _unique: string) {}
  },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getProductDetail: vi.fn().mockResolvedValue({ data: undefined }),
    getFilterGroups: vi.fn().mockResolvedValue({ data: [] }),
    getElementType: vi.fn().mockResolvedValue({ data: null }),
  },
}));

import {
  MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS,
  MerchelloProductsWorkspaceContext,
} from "@products/contexts/products-workspace.context.js";
import type { ProductRootDetailDto } from "@products/types/product.types.js";

describe("MerchelloProductsWorkspaceContext (Umbraco 17 & AI contract)", () => {
  it("exposes UMB_CONTENT_WORKSPACE_CONTEXT and UMB_PROPERTY_STRUCTURE_WORKSPACE_CONTEXT contracts", async () => {
    const context = new MerchelloProductsWorkspaceContext({} as never);

    expect(context.IS_CONTENT_WORKSPACE_CONTEXT).toBe(true);
    expect(await firstValueFrom(context.structure.variesByCulture)).toBe(false);
    expect(await firstValueFrom(context.structure.variesBySegment)).toBe(false);
    expect(await firstValueFrom(context.structure.contentTypeAliases)).toContain(
      MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS,
    );

    const properties = await context.structure.getContentTypeProperties();
    expect(properties.some((p) => p.alias === "description")).toBe(true);
    expect(properties.some((p) => p.alias === "metaDescription")).toBe(true);

    const metaProp = await context.structure.getPropertyStructureByAlias("metaDescription");
    expect(metaProp?.name).toBe("Meta Description");
  });

  it("merges live draft edits into getData() and bridges AI field edits and save handlers", async () => {
    const context = new MerchelloProductsWorkspaceContext({} as never);

    const baseProduct = {
      id: "prod-1",
      rootName: "Original Chair",
      metaDescription: "Original meta",
      productTypeName: "Office Furniture",
      elementTypeAlias: "chairSpecs",
      variants: [],
      productOptions: [],
    } as unknown as ProductRootDetailDto;

    context.updateProduct(baseProduct);
    context.syncDraft(
      { rootName: "Updated Draft Chair", metaDescription: "Draft meta" },
      { sku: "DRAFT-SKU" },
    );

    const merged = context.getData();
    expect(merged?.rootName).toBe("Updated Draft Chair");
    expect(merged?.metaDescription).toBe("Draft meta");
    expect(context.getDraftVariant()?.sku).toBe("DRAFT-SKU");
    expect(await firstValueFrom(context.name)).toBe("Updated Draft Chair");

    const aliases = await firstValueFrom(context.structure.contentTypeAliases);
    expect(aliases).toContain(MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS);
    expect(aliases).toContain("chairSpecs");
    expect(aliases).toContain("office-furniture");

    const fieldHandler = vi.fn().mockResolvedValue({ success: true });
    const saveHandler = vi.fn().mockResolvedValue(undefined);
    context.registerEditorBridge(fieldHandler, saveHandler);

    const changeResult = await context.applyFieldChange("metaDescription", "AI improved meta");
    expect(changeResult).toEqual({ success: true });
    expect(fieldHandler).toHaveBeenCalledWith("metaDescription", "AI improved meta");

    await context.requestSubmit();
    expect(saveHandler).toHaveBeenCalledOnce();

    context.unregisterEditorBridge();
    const unknownResult = await context.applyFieldChange("nonExistentProperty", "value");
    expect(unknownResult.success).toBe(false);
    await expect(context.requestSubmit()).rejects.toThrow(/not mounted/i);
  });
});
