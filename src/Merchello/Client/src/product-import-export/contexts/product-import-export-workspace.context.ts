import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UMB_AUTH_CONTEXT } from "@umbraco-cms/backoffice/auth";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import { UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import {
  HubConnectionBuilder,
  HubConnectionState,
  type HubConnection,
} from "@umbraco-cms/backoffice/external/signalr";
import { MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import {
  DataSyncEntityType,
  type DataSyncProgressUpdate,
  type DataSyncRunDto,
  type DataSyncSessionDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";

export const MERCHELLO_PRODUCT_IMPORT_EXPORT_WORKSPACE_ALIAS =
  "Merchello.ProductImportExport.Workspace";

const DATA_SYNC_HUB_PATH = "/umbraco/merchello/dataSyncHub";

function buildDataSyncHubUrl(): string {
  const storeId = getActiveStoreId();
  if (storeId && storeId.toLowerCase() !== ALL_STORES_TOKEN) {
    return `${DATA_SYNC_HUB_PATH}?storeId=${encodeURIComponent(storeId)}`;
  }
  return DATA_SYNC_HUB_PATH;
}

export class MerchelloProductImportExportWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_PRODUCT_IMPORT_EXPORT_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("import-export");
  readonly unique = this.#unique.asObservable();

  #selectedEntity = new UmbObjectState<DataSyncEntityType>(DataSyncEntityType.Products);
  readonly selectedEntity = this.#selectedEntity.asObservable();

  #activeSession = new UmbObjectState<DataSyncSessionDto | null>(null);
  readonly activeSession = this.#activeSession.asObservable();

  #activeRun = new UmbObjectState<DataSyncRunDto | null>(null);
  readonly activeRun = this.#activeRun.asObservable();

  #liveProgress = new UmbObjectState<DataSyncProgressUpdate | null>(null);
  readonly liveProgress = this.#liveProgress.asObservable();

  #connection?: HubConnection;
  #subscribedRunId?: string;
  #connectionGeneration = 0;
  #destroyed = false;

  #handleStoreChanged = (): void => {
    if (this.#destroyed) return;
    const generation = ++this.#connectionGeneration;
    this.#activeSession.setValue(null);
    this.#activeRun.setValue(null);
    this.#liveProgress.setValue(null);
    this.#subscribedRunId = undefined;
    if (this.#connection) {
      const old = this.#connection;
      this.#connection = undefined;
      old.stop().catch(() => {}).finally(() => {
        if (!this.#destroyed && generation === this.#connectionGeneration) {
          void this.#connectProgressHub();
        }
      });
    } else {
      void this.#connectProgressHub();
    }
  };

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());
    this.provideContext(MERCHELLO_DATA_SYNC_STUDIO_CONTEXT, this);

    if (typeof window !== "undefined") {
      window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }

    this.#entityContext.setEntityType(MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE);
    this.#entityContext.setUnique("import-export");

    new MerchelloTreeExpansionController(this, MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE, "import-export");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/import-export",
        component: () =>
          import("@product-import-export/components/product-import-export-workspace-editor.element.js"),
        setup: () => {
          this.#connectProgressHub();
        },
      },
      {
        path: "",
        redirectTo: "edit/import-export",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE;
  }

  getUnique(): string {
    return "import-export";
  }

  setSelectedEntity(entityType: DataSyncEntityType): void {
    this.#selectedEntity.setValue(entityType);
  }

  getSelectedEntity(): DataSyncEntityType {
    return this.#selectedEntity.getValue() ?? DataSyncEntityType.Products;
  }

  setActiveSession(session: DataSyncSessionDto | null): void {
    this.#activeSession.setValue(session);
    if (session) {
      this.#selectedEntity.setValue(session.entityType);
    }
  }

  setActiveRun(run: DataSyncRunDto | null): void {
    const previousRunId = this.#subscribedRunId;
    this.#activeRun.setValue(run);
    const nextRunId = run?.id;

    if (previousRunId && previousRunId !== nextRunId) {
      this.#subscribedRunId = undefined;
      void this.#unsubscribeRun(previousRunId);
    }

    if (nextRunId && nextRunId !== previousRunId) {
      this.#subscribedRunId = nextRunId;
      void this.#subscribeRun(nextRunId);
    }
  }

  navigateToView(pathname: "migration" | "workbench" | "export" | "history"): void {
    const base = window.location.pathname.replace(/\/view\/[^/]+$/, "");
    const target = `${base}/view/${pathname}`;
    window.history.pushState({}, "", target);
    window.dispatchEvent(new PopStateEvent("popstate"));
  }

  openWorkbenchForEntity(entityType: DataSyncEntityType): void {
    this.#selectedEntity.setValue(entityType);
    this.#activeSession.setValue(null);
    this.#activeRun.setValue(null);
    this.navigateToView("workbench");
  }

  openWorkbenchWithSession(session: DataSyncSessionDto): void {
    this.#selectedEntity.setValue(session.entityType);
    this.#activeSession.setValue(session);
    this.#activeRun.setValue(null);
    this.navigateToView("workbench");
  }

  override destroy(): void {
    this.#destroyed = true;
    this.#connectionGeneration++;
    if (typeof window !== "undefined") {
      window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }
    if (this.#connection) {
      this.#connection.stop().catch(() => {});
      this.#connection = undefined;
    }
    super.destroy();
  }

  async #connectProgressHub(): Promise<void> {
    if (this.#destroyed) return;
    if (this.#connection && this.#connection.state !== HubConnectionState.Disconnected) return;

    const generation = ++this.#connectionGeneration;

    try {
      const authContext = await this.getContext(UMB_AUTH_CONTEXT);
      if (this.#destroyed || generation !== this.#connectionGeneration) return;

      const tokenFn = authContext?.getOpenApiConfiguration()?.token;
      const connection = new HubConnectionBuilder()
        .withUrl(buildDataSyncHubUrl(), {
          withCredentials: true,
          accessTokenFactory: async () => {
            const token = tokenFn ? await tokenFn() : undefined;
            return token ?? "";
          },
        })
        .withAutomaticReconnect()
        .build();

      connection.on("DataSyncProgress", (update: DataSyncProgressUpdate) => {
        if (this.#destroyed || generation !== this.#connectionGeneration) return;
        this.#liveProgress.setValue(update);
      });

      connection.onreconnected(() => {
        if (!this.#destroyed && generation === this.#connectionGeneration && this.#subscribedRunId) {
          void this.#subscribeRun(this.#subscribedRunId);
        }
      });

      this.#connection = connection;
      await connection.start();
      if (this.#destroyed || generation !== this.#connectionGeneration) {
        if (this.#connection === connection) {
          this.#connection = undefined;
        }
        connection.stop().catch(() => {});
        return;
      }

      if (this.#subscribedRunId) {
        await this.#subscribeRun(this.#subscribedRunId);
      }
    } catch {
      // Fallback polling inside active run components handles progress gracefully if SignalR is unavailable
    }
  }

  async #subscribeRun(runId: string): Promise<void> {
    if (this.#destroyed || !this.#connection || this.#connection.state !== HubConnectionState.Connected) {
      return;
    }
    try {
      await this.#connection.invoke("SubscribeRun", runId);
    } catch {
      // Fallback polling handles progress if group subscription is denied or unavailable
    }
  }

  async #unsubscribeRun(runId: string): Promise<void> {
    if (!this.#connection || this.#connection.state !== HubConnectionState.Connected) {
      return;
    }
    try {
      await this.#connection.invoke("UnsubscribeRun", runId);
    } catch {
      // Ignore cleanup errors on disconnect
    }
  }
}

export const MERCHELLO_DATA_SYNC_STUDIO_CONTEXT = new UmbContextToken<MerchelloProductImportExportWorkspaceContext>(
  "MerchelloDataSyncStudioContext"
);

export { MerchelloProductImportExportWorkspaceContext as api };
