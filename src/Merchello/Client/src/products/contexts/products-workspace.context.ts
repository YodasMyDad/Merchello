import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbArrayState, UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { of, type Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_PRODUCTS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import type { ProductRootDetailDto, ProductVariantDto } from "@products/types/product.types.js";
import type { ProductFilterGroupDto } from "@filters/types/filters.types.js";
import type { ElementTypeDto } from "@products/types/element-type.types.js";
import type {
  MerchelloFieldChangeHandler,
  MerchelloFieldChangeResult,
  MerchelloSaveHandler,
} from "@shared/types/workspace-ai-bridge.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";

export const MERCHELLO_PRODUCTS_WORKSPACE_ALIAS = "Merchello.Products.Workspace";
export const MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS = "merchello-product";

export interface MerchelloProductPropertyStructure {
  alias: string;
  name: string;
  editorAlias: string;
  dataType: { unique: string };
}

const BUILT_IN_PRODUCT_PROPERTIES: readonly MerchelloProductPropertyStructure[] = [
  { alias: "rootName", name: "Product Name", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "description", name: "Description", editorAlias: "Umbraco.RichText", dataType: { unique: "" } },
  { alias: "rootUrl", name: "Product URL", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "pageTitle", name: "Page Title", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "metaDescription", name: "Meta Description", editorAlias: "Umbraco.TextArea", dataType: { unique: "" } },
  { alias: "canonicalUrl", name: "Canonical URL", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "noIndex", name: "Hide from Search Engines", editorAlias: "Umbraco.TrueFalse", dataType: { unique: "" } },
  { alias: "shoppingFeedBrand", name: "Brand", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "shoppingFeedCondition", name: "Condition", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "googleShoppingFeedCategory", name: "Shopping Category", editorAlias: "Umbraco.TextBox", dataType: { unique: "" } },
  { alias: "isDigitalProduct", name: "Digital Product", editorAlias: "Umbraco.TrueFalse", dataType: { unique: "" } },
];

/**
 * Unified workspace context for products - handles both list and detail views.
 * Exposes standard Umbraco 17 entity/content workspace primitives so native
 * Umbraco extensions (including Umbraco.AI Prompts, TipTap AI toolbar, and
 * Contextual Copilot) integrate seamlessly with Merchello products.
 */
export class MerchelloProductsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  /**
   * Marker satisfying Umbraco's UMB_CONTENT_WORKSPACE_CONTEXT discriminator so
   * built-in content property actions (such as Umbraco.AI.Prompt) and editors
   * operate natively on Merchello product fields.
   */
  public readonly IS_CONTENT_WORKSPACE_CONTEXT = true as const;

  readonly workspaceAlias = MERCHELLO_PRODUCTS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  // Reactive entity identity & name (observed by Umbraco & Umbraco.AI workspace registry)
  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  #contentTypeAliases = new UmbArrayState<string>([MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS], (a) => a);

  // Product detail state
  #productRootId?: string;
  #isNew = false;
  #product = new UmbObjectState<ProductRootDetailDto | undefined>(undefined);
  readonly product = this.#product.asObservable();

  // Live unsaved draft snapshot synced from product-detail.element.ts
  #draftProduct?: Partial<ProductRootDetailDto>;
  #draftVariant?: Partial<ProductVariantDto>;
  #fieldChangeHandler?: MerchelloFieldChangeHandler;
  #saveHandler?: MerchelloSaveHandler;

  // Variant editing state
  #variantId = new UmbStringState<string | undefined>(undefined);
  readonly variantId = this.#variantId.asObservable();

  // Element Type state for custom content properties
  #elementType = new UmbObjectState<ElementTypeDto | null>(null);
  readonly elementType = this.#elementType.asObservable();

  #elementPropertyValues = new UmbObjectState<Record<string, unknown>>({});
  readonly elementPropertyValues = this.#elementPropertyValues.asObservable();

  // Shared reference data
  #filterGroups = new UmbArrayState<ProductFilterGroupDto>([], (g) => g.id);
  readonly filterGroups = this.#filterGroups.asObservable();
  #filterGroupsLoaded = false;

  /**
   * Lightweight content-structure surface consumed by Umbraco property editors
   * (TipTap / Block List) and Umbraco.AI.Prompt scope conditions.
   */
  readonly structure = {
    variesByCulture: of(false),
    variesBySegment: of(false),
    contentTypeAliases: this.#contentTypeAliases.asObservable(),
    getContentTypeProperties: async (): Promise<MerchelloProductPropertyStructure[]> =>
      this.#getAllPropertyStructures(),
    getPropertyStructureByAlias: async (alias: string): Promise<MerchelloProductPropertyStructure | undefined> =>
      this.#getAllPropertyStructures().find((p) => p.alias.toLowerCase() === alias.toLowerCase()),
  };

  #handleStoreChanged = (): void => {
    this.#filterGroupsLoaded = false;
    this.#filterGroups.setValue([]);
    if (this.#productRootId && !this.#isNew) {
      void this.reload();
    }
  };

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);

    this.#entityContext.setEntityType(MERCHELLO_PRODUCTS_ENTITY_TYPE);
    this.#entityContext.setUnique("products");

    new MerchelloTreeExpansionController(this, MERCHELLO_PRODUCTS_ENTITY_TYPE, "products");

    this.routes = new UmbWorkspaceRouteManager(host);

    // Routes ordered by specificity (most specific first)
    // All routes nested under "edit/products" so tree item path matching works
    // Tree item path: section/merchello/workspace/merchello-products/edit/products
    this.routes.setRoutes([
      // Variant detail route
      {
        path: "edit/products/:id/variant/:variantId",
        component: () => import("@products/components/variant-detail.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          const productId = info.match.params.id;
          const variantId = info.match.params.variantId;
          this.#variantId.setValue(variantId);
          this.#setActiveIdentity(productId);
          this.load(productId);
        },
      },
      // Create product route (before :id to avoid matching "create" as an id)
      {
        path: "edit/products/create",
        component: () => import("@products/components/product-detail.element.js"),
        setup: () => {
          this.#isNew = true;
          this.#productRootId = undefined;
          this.#variantId.setValue(undefined);
          this.#draftProduct = undefined;
          this.#draftVariant = undefined;
          this._resetElementTypeState();
          const empty = this._createEmptyProduct();
          this.#product.setValue(empty);
          this.#name.setValue(lookupLocalizedTerm("merchelloProducts_newProduct") ?? "New Product");
          this.#updateContentTypeAliases(empty);
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      // Product detail route (GUID parameter — exclude "view" so workspace views like
      // "edit/products/view/products" and "edit/products/view/seo" fall through to "edit/products")
      {
        path: "edit/products/(?!view(?:/|$)):id",
        component: () => import("@products/components/product-detail.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          this.#variantId.setValue(undefined);
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          this.load(id);
        },
      },
      // Products list route
      {
        path: "edit/products",
        component: () => import("@products/components/products-workspace-editor.element.js"),
        setup: () => {
          // Reset detail state when viewing list
          this.#productRootId = undefined;
          this.#product.setValue(undefined);
          this.#draftProduct = undefined;
          this.#draftVariant = undefined;
          this.#variantId.setValue(undefined);
          this.#isNew = false;
          this.#name.setValue(undefined);
          this._resetElementTypeState();
          this.#contentTypeAliases.setValue([MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS]);
          this.#entityContext.setUnique("products");
          this.#unique.setValue(undefined);
        },
      },
      // Default redirect
      {
        path: "",
        redirectTo: "edit/products",
      },
    ]);
  }

  override destroy(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.destroy();
  }

  getEntityType(): string {
    return MERCHELLO_PRODUCTS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#productRootId) return this.#productRootId;
    if (this.#isNew) return "new";
    return "products";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  getIsNew(): boolean {
    return this.#isNew;
  }

  getName(): string {
    return (
      this.#draftProduct?.rootName ||
      this.#product.getValue()?.rootName ||
      (this.#isNew
        ? (lookupLocalizedTerm("merchelloProducts_newProduct") ?? "New Product")
        : (lookupLocalizedTerm("merchelloProducts_untitledProduct") ?? "Untitled Product"))
    );
  }

  /**
   * True when an individual product is loaded or being created (false on the list route).
   */
  hasActiveProduct(): boolean {
    return this.#isNew || Boolean(this.#product.getValue());
  }

  /**
   * Returns the latest product representation (including unsaved editor edits when present).
   */
  getData(): ProductRootDetailDto | undefined {
    const base = this.#product.getValue();
    if (!base && !this.#draftProduct) return undefined;
    return {
      ...(base ?? this._createEmptyProduct()),
      ...(this.#draftProduct ?? {}),
      elementProperties: this.#elementPropertyValues.getValue(),
    };
  }

  getDraftVariant(): Partial<ProductVariantDto> | undefined {
    return this.#draftVariant;
  }

  getActiveVariantId(): string | undefined {
    return this.#variantId.getValue();
  }

  getElementType(): ElementTypeDto | null {
    return this.#elementType.getValue();
  }

  /**
   * Satisfies Umbraco's UMB_PROPERTY_STRUCTURE_WORKSPACE_CONTEXT discriminator.
   */
  propertyStructureById(id: string): Observable<MerchelloProductPropertyStructure | undefined> {
    const match = this.#getAllPropertyStructures().find((p) => p.alias === id || p.dataType.unique === id);
    return of(match);
  }

  // Editor bridge for live draft sync, AI value staging, and save

  syncDraft(
    productDraft: Partial<ProductRootDetailDto>,
    variantDraft?: Partial<ProductVariantDto>,
    elementProperties?: Record<string, unknown>,
  ): void {
    this.#draftProduct = { ...productDraft };
    if (variantDraft) {
      this.#draftVariant = { ...variantDraft };
    }
    if (elementProperties) {
      this.#elementPropertyValues.setValue({ ...elementProperties });
    }
    if (typeof productDraft.rootName === "string") {
      this.#name.setValue(
        productDraft.rootName ||
          (this.#isNew
            ? (lookupLocalizedTerm("merchelloProducts_newProduct") ?? "New Product")
            : (lookupLocalizedTerm("merchelloProducts_untitledProduct") ?? "Untitled Product")),
      );
    }
    this.#updateContentTypeAliases(this.getData());
  }

  registerEditorBridge(fieldHandler: MerchelloFieldChangeHandler, saveHandler: MerchelloSaveHandler): void {
    this.#fieldChangeHandler = fieldHandler;
    this.#saveHandler = saveHandler;
  }

  unregisterEditorBridge(): void {
    this.#fieldChangeHandler = undefined;
    this.#saveHandler = undefined;
  }

  async applyFieldChange(path: string, value: unknown): Promise<MerchelloFieldChangeResult> {
    if (this.#fieldChangeHandler) {
      return await this.#fieldChangeHandler(path, value);
    }

    const current = this.getData();
    if (!current) {
      return { success: false, error: "No product is currently open in the workspace." };
    }

    if (path in current) {
      const updated = { ...current, [path]: value } as ProductRootDetailDto;
      this.#product.setValue(updated);
      this.#draftProduct = updated;
      if (path === "rootName" && typeof value === "string") {
        this.#name.setValue(value);
      }
      return { success: true };
    }

    const elementProp = this.#elementType.getValue()?.properties.find(
      (p) => p.alias.toLowerCase() === path.toLowerCase(),
    );
    if (elementProp) {
      this.setElementPropertyValue(elementProp.alias, value);
      return { success: true };
    }

    return { success: false, error: `Unknown product property "${path}".` };
  }

  async requestSubmit(): Promise<void> {
    if (!this.#saveHandler) {
      throw new Error("Product editor is not mounted and cannot be saved.");
    }
    await this.#saveHandler();
  }

  // Product loading and management

  async load(unique: string): Promise<void> {
    this.#setActiveIdentity(unique);
    const { data, error } = await MerchelloApi.getProductDetail(unique);
    if (error) {
      this._resetElementTypeState();
      return;
    }
    this.#draftProduct = undefined;
    this.#draftVariant = undefined;
    this.#product.setValue(data);
    this.#name.setValue(data?.rootName ?? (lookupLocalizedTerm("merchelloProducts_untitledProduct") ?? "Untitled Product"));
    this.#elementPropertyValues.setValue(data?.elementProperties ?? {});
    this.#updateContentTypeAliases(data);
    await this.loadElementType(data?.elementTypeAlias ?? null);
  }

  async reload(): Promise<void> {
    if (this.#productRootId) {
      await this.load(this.#productRootId);
    }
  }

  updateProduct(product: ProductRootDetailDto): void {
    this.#product.setValue(product);
    this.#draftProduct = { ...product };
    if (product.id && (this.#isNew || this.#productRootId !== product.id)) {
      this.#isNew = false;
      this.#setActiveIdentity(product.id);
    }
    this.#name.setValue(product.rootName || (lookupLocalizedTerm("merchelloProducts_untitledProduct") ?? "Untitled Product"));
    this.#elementPropertyValues.setValue(product.elementProperties ?? {});
    this.#updateContentTypeAliases(product);
    this.loadElementType(product.elementTypeAlias ?? null).catch(() => undefined);
  }

  /**
   * Patches one or more variants in the loaded product without resetting unsaved
   * product-root draft edits. Used after inline variant grid saves.
   */
  patchVariants(updatedVariants: ProductVariantDto[]): void {
    const current = this.#product.getValue();
    if (!current || updatedVariants.length === 0) return;

    const byId = new Map(updatedVariants.map((variant) => [variant.id, variant]));
    const nextVariants = current.variants.map((existing) => byId.get(existing.id) ?? existing);
    const patched: ProductRootDetailDto = {
      ...current,
      variants: nextVariants,
    };
    this.#product.setValue(patched);
    if (this.#draftProduct) {
      this.#draftProduct = {
        ...this.#draftProduct,
        variants: nextVariants,
      };
    }
  }

  // Element Type Methods

  async loadElementType(elementTypeAlias?: string | null): Promise<void> {
    if (!elementTypeAlias) {
      this.#elementType.setValue(null);
      return;
    }

    const { data, error } = await MerchelloApi.getProductElementType(elementTypeAlias);
    if (error) {
      return;
    }
    this.#elementType.setValue(data ?? null);
  }

  // Shared Reference Data Methods

  async loadFilterGroups(): Promise<void> {
    if (this.#filterGroupsLoaded) return;
    this.#filterGroupsLoaded = true;

    const { data, error } = await MerchelloApi.getFilterGroups();
    if (error) {
      this.#filterGroupsLoaded = false;
      return;
    }

    this.#filterGroups.setValue(data ?? []);
  }

  getFilterGroups(): ProductFilterGroupDto[] {
    return this.#filterGroups.getValue();
  }

  setElementPropertyValue(alias: string, value: unknown): void {
    const current = this.#elementPropertyValues.getValue();
    this.#elementPropertyValues.setValue({ ...current, [alias]: value });
  }

  setElementPropertyValues(values: Record<string, unknown>): void {
    this.#elementPropertyValues.setValue(values);
  }

  getElementPropertyValues(): Record<string, unknown> {
    return this.#elementPropertyValues.getValue();
  }

  #setActiveIdentity(id: string): void {
    this.#productRootId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  #updateContentTypeAliases(product?: Partial<ProductRootDetailDto> | null): void {
    const aliases: string[] = [MERCHELLO_PRODUCT_CONTENT_TYPE_ALIAS];
    if (product?.elementTypeAlias) {
      aliases.push(product.elementTypeAlias);
    }
    if (product?.productTypeName) {
      const slug = product.productTypeName
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, "-")
        .replace(/^-|-$/g, "");
      if (slug && !aliases.includes(slug)) {
        aliases.push(slug);
      }
    }
    this.#contentTypeAliases.setValue(aliases);
  }

  #getAllPropertyStructures(): MerchelloProductPropertyStructure[] {
    const elementProps: MerchelloProductPropertyStructure[] = (this.#elementType.getValue()?.properties ?? []).map((p) => ({
      alias: p.alias,
      name: p.name,
      editorAlias: p.propertyEditorUiAlias,
      dataType: { unique: p.dataTypeId },
    }));
    return [...BUILT_IN_PRODUCT_PROPERTIES, ...elementProps];
  }

  private _resetElementTypeState(): void {
    this.#elementType.setValue(null);
    this.#elementPropertyValues.setValue({});
  }

  private _createEmptyProduct(): ProductRootDetailDto {
    return {
      id: "",
      rootName: "",
      rootImages: [],
      rootUrl: null,
      googleShoppingFeedCategory: null,
      shoppingFeedBrand: null,
      shoppingFeedCondition: "new",
      isDigitalProduct: false,
      digitalDeliveryMethod: null,
      digitalFileIds: null,
      downloadLinkExpiryDays: null,
      maxDownloadsPerLink: null,
      aggregateStockStatus: "InStock",
      aggregateStockStatusLabel: "",
      aggregateStockStatusCssClass: "",
      defaultPackageConfigurations: [],
      description: null,
      metaDescription: null,
      pageTitle: null,
      noIndex: false,
      openGraphImage: null,
      canonicalUrl: null,
      elementTypeAlias: null,
      elementProperties: {},
      taxGroupId: "",
      taxGroupName: null,
      productTypeId: "",
      productTypeName: null,
      collectionIds: [],
      warehouseIds: [],
      productOptions: [],
      variants: [],
      availableShippingOptions: [],
    };
  }
}

export const MERCHELLO_PRODUCTS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloProductsWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloProductsWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_PRODUCTS_ENTITY_TYPE,
);

export { MerchelloProductsWorkspaceContext as api };
