import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbBooleanState, UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_COLLECTIONS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import type { ProductCollectionDetailDto } from "@products/types/product.types.js";
import { MerchelloApi } from "@api/merchello-api.js";

export const MERCHELLO_COLLECTIONS_WORKSPACE_ALIAS = "Merchello.Collections.Workspace";

export class MerchelloCollectionsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_COLLECTIONS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #collection = new UmbObjectState<ProductCollectionDetailDto | undefined>(undefined);
  readonly collection = this.#collection.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #loadError = new UmbStringState<string | undefined>(undefined);
  readonly loadError = this.#loadError.asObservable();

  #collectionId?: string;
  #isNew = false;
  #loadSeq = 0;

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_COLLECTIONS_ENTITY_TYPE);
    this.#entityContext.setUnique("collections");
    new MerchelloTreeExpansionController(this, MERCHELLO_COLLECTIONS_ENTITY_TYPE, "collections");

    this.routes = new UmbWorkspaceRouteManager(host);

    // Ordered by specificity: create -> :id -> list -> default redirect
    this.routes.setRoutes([
      {
        path: "edit/collections/create",
        component: () => import("@collections/components/collection-detail.element.js"),
        setup: () => {
          this.#loadSeq++;
          this.#isNew = true;
          this.#collectionId = undefined;
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          this.#collection.setValue(this.#createEmptyCollection());
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      {
        path: "edit/collections/:id",
        component: () => import("@collections/components/collection-detail.element.js"),
        setup: (_component, info) => {
          const id = info.match.params.id;
          const alreadyLoaded = this.#collectionId === id && this.#collection.getValue()?.id === id;
          this.#isNew = false;
          this.#collectionId = id;
          this.#entityContext.setUnique(id);
          this.#unique.setValue(id);
          if (!alreadyLoaded) {
            void this.load(id);
          }
        },
      },
      {
        path: "edit/collections",
        component: () => import("@collections/components/collections-workspace-editor.element.js"),
        setup: () => {
          this.#loadSeq++;
          this.#isNew = false;
          this.#collectionId = undefined;
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          this.#collection.setValue(undefined);
          this.#entityContext.setUnique("collections");
          this.#unique.setValue(undefined);
        },
      },
      {
        path: "",
        redirectTo: "edit/collections",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_COLLECTIONS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#collectionId) return this.#collectionId;
    if (this.#isNew) return "new";
    return "collections";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  async load(id: string): Promise<void> {
    const seq = ++this.#loadSeq;
    this.#collectionId = id;
    this.#isLoading.setValue(true);
    this.#loadError.setValue(undefined);

    const { data, error } = await MerchelloApi.getProductCollectionDetail(id);
    if (seq !== this.#loadSeq) return;

    this.#isLoading.setValue(false);
    if (error || !data) {
      this.#loadError.setValue(error?.message || "NOT_FOUND");
      this.#collection.setValue(undefined);
      return;
    }

    this.#collection.setValue(data);
  }

  async reload(): Promise<void> {
    if (this.#collectionId) {
      await this.load(this.#collectionId);
    }
  }

  updateCollection(collection: ProductCollectionDetailDto): void {
    this.#isNew = false;
    this.#collectionId = collection.id;
    this.#entityContext.setUnique(collection.id);
    this.#unique.setValue(collection.id);
    this.#loadError.setValue(undefined);
    this.#collection.setValue(collection);
  }

  #createEmptyCollection(): ProductCollectionDetailDto {
    return {
      id: "",
      name: "",
      slug: "",
      description: null,
      imageMediaKey: null,
      imageUrl: null,
      pageTitle: null,
      metaDescription: null,
      noIndex: false,
      defaultSortOrder: "Featured",
      collectionType: "Manual",
      ruleMatchMode: "All",
      rules: [],
      productCount: 0,
      lastEvaluatedAtUtc: null,
      dateCreatedUtc: null,
      dateUpdatedUtc: null,
    };
  }
}

export { MerchelloCollectionsWorkspaceContext as api };
