import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getStoreSettings: vi.fn(),
  getWarehousesList: vi.fn(),
  getLocalityCountries: vi.fn(),
  getWarehouseDetail: vi.fn(),
  getShippingOptions: vi.fn(),
  getTaxGroups: vi.fn(),
  getDataSyncOverview: vi.fn(),
  getDataSyncRuns: vi.fn(),
  getDataSyncRun: vi.fn(),
  getDataSyncPresets: vi.fn(),
  startDataSyncExport: vi.fn(),
  commitDataSyncSession: vi.fn(),
  uploadDataSyncSession: vi.fn(),
}));

const storeState = vi.hoisted(() => ({
  activeStoreId: "store-a" as string | null,
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({
      strings: [...strings],
      values,
    }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    property: () => (_proto: unknown, _key: string) => {},
    state: () => (_proto: unknown, _key: string) => {},
    query: () => (_proto: unknown, _key: string) => {},
  };
});

const observedCallbacks = vi.hoisted(() => new Map<unknown, (val: unknown) => void>());
const studioContextMock = vi.hoisted(() => ({
  selectedEntity: Symbol("selectedEntity"),
  activeSession: Symbol("activeSession"),
  liveProgress: Symbol("liveProgress"),
  setActiveRun: vi.fn(),
  setActiveSession: vi.fn(),
  openWorkbenchForEntity: vi.fn(),
  openWorkbenchWithSession: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, cb: (ctx: unknown) => void): void {
        if (token && String(token).includes("DataSyncStudio")) {
          cb(studioContextMock);
        }
      }
      observe(obs: unknown, cb: (val: unknown) => void): void {
        observedCallbacks.set(obs, cb);
      }
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {},
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: apiMocks.getStoreSettings,
  refreshStoreSettings: vi.fn().mockResolvedValue({}),
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    get activeStoreId(): string | null {
      return storeState.activeStoreId;
    }
    get isMultiStore(): boolean {
      return true;
    }
    get stores(): unknown[] {
      return [{ id: "store-a" }, { id: "store-b" }];
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  MERCHELLO_STORE_CHANGED_EVENT: "merchello:store-changed",
  getActiveStoreId: () => storeState.activeStoreId,
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
    hasAny(): boolean {
      return true;
    }
    hasAll(): boolean {
      return true;
    }
  },
}));

vi.mock("@product-import-export/contexts/product-import-export-workspace.context.js", () => ({
  MERCHELLO_DATA_SYNC_STUDIO_CONTEXT: "MerchelloDataSyncStudioContext",
}));

import { MerchelloSimpleShippingWorkspaceElement } from "@shipping/components/simple-shipping-workspace.element.js";
import { MerchelloDataSyncImportWorkbenchElement } from "@product-import-export/components/data-sync-import-workbench.element.js";
import { MerchelloDataSyncExportViewElement } from "@product-import-export/components/data-sync-export-view.element.js";
import { MerchelloDataSyncHistoryViewElement } from "@product-import-export/components/data-sync-history-view.element.js";
import { MerchelloDataSyncMigrationHubElement } from "@product-import-export/components/data-sync-migration-hub.element.js";
import { DataSyncEntityType, DataSyncRunStatus } from "@product-import-export/types/data-sync.types.js";

describe("S13-03 multi-store reactivity and polling cleanup", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    observedCallbacks.clear();
    storeState.activeStoreId = "store-a";
    apiMocks.getStoreSettings.mockResolvedValue({ defaultWarehouseId: "wh-a" });
    apiMocks.getWarehousesList.mockResolvedValue({ data: [{ id: "wh-a", name: "Warehouse A" }] });
    apiMocks.getLocalityCountries.mockResolvedValue({ data: [] });
    apiMocks.getWarehouseDetail.mockResolvedValue({ data: { id: "wh-a", name: "Warehouse A", serviceRegions: [] } });
    apiMocks.getShippingOptions.mockResolvedValue({ data: [] });
    apiMocks.getTaxGroups.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncPresets.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncOverview.mockResolvedValue({
      data: {
        productRootCount: 5,
        variantCount: 10,
        warehouseCount: 1,
        customerCount: 2,
        customerAddressCount: 2,
        totalInvoiceCount: 3,
        importedInvoiceCount: 0,
      },
    });
    apiMocks.getDataSyncRuns.mockResolvedValue({ data: { items: [{ id: "run-a" }], totalPages: 1 } });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("reloads simple-shipping-workspace on store switch and clears state in All Stores mode", async () => {
    const el = new MerchelloSimpleShippingWorkspaceElement();
    el.connectedCallback();
    await vi.waitFor(() => expect(apiMocks.getWarehouseDetail).toHaveBeenCalledWith("wh-a"));
    expect((el as any)._location?.id).toBe("wh-a");

    // Switch to Store B
    storeState.activeStoreId = "store-b";
    apiMocks.getStoreSettings.mockResolvedValue({ defaultWarehouseId: "wh-b" });
    apiMocks.getWarehousesList.mockResolvedValue({ data: [{ id: "wh-b", name: "Warehouse B" }] });
    apiMocks.getWarehouseDetail.mockResolvedValue({ data: { id: "wh-b", name: "Warehouse B", serviceRegions: [] } });

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    await vi.waitFor(() => expect(apiMocks.getWarehouseDetail).toHaveBeenCalledWith("wh-b"));
    expect((el as any)._location?.id).toBe("wh-b");

    // Switch to All Stores -> clears location and avoids loading
    storeState.activeStoreId = "all";
    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect((el as any)._location).toBeNull();
    expect((el as any)._shippingOptions).toEqual([]);

    el.disconnectedCallback();
  });

  it("clears workbench session, edits, and polling when activeSession emits null or store changes", async () => {
    vi.useFakeTimers();
    const el = new MerchelloDataSyncImportWorkbenchElement();
    el.connectedCallback();

    const activeSessionCb = observedCallbacks.get(studioContextMock.activeSession);
    expect(activeSessionCb).toBeDefined();

    // Populate Store A session and start polling a run
    activeSessionCb!({
      id: "sess-a",
      entityType: DataSyncEntityType.Products,
      sourceAdapterAlias: "shopify-csv",
      columnMappings: [],
    });
    expect((el as any)._session?.id).toBe("sess-a");
    (el as any)._activeRun = { id: "run-a", status: DataSyncRunStatus.Running };
    (el as any)._pendingCellEdits.set("1:sku", { rowNumber: 1, column: "sku", value: "X" });
    apiMocks.getDataSyncRun.mockResolvedValue({ error: { message: "404 Not Found" } });
    (el as any)._startPolling("run-a");

    // 1. activeSession emits null -> resets session/run/edits and stops polling
    activeSessionCb!(null);
    expect((el as any)._session).toBeNull();
    expect((el as any)._activeRun).toBeNull();
    expect((el as any)._pendingCellEdits.size).toBe(0);

    await vi.advanceTimersByTimeAsync(4500);
    expect(apiMocks.getDataSyncRun).not.toHaveBeenCalled();

    // 2. Store change also clears state and re-fetches reference data
    apiMocks.getWarehousesList.mockClear();
    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect(apiMocks.getWarehousesList).toHaveBeenCalledTimes(1);

    el.disconnectedCallback();
  });

  it("wires setActiveRun on export start and stops polling on store change or 404 error", async () => {
    vi.useFakeTimers();
    const el = new MerchelloDataSyncExportViewElement();
    el.connectedCallback();

    const exportRun = {
      id: "exp-1",
      status: DataSyncRunStatus.Running,
      entityTypeLabel: "Products",
    };
    apiMocks.startDataSyncExport.mockResolvedValue({ data: exportRun });
    apiMocks.getDataSyncRun.mockResolvedValue({ error: new Error("Not found"), statusCode: 404 });

    await (el as any)._startExport();
    expect(studioContextMock.setActiveRun).toHaveBeenCalledWith(exportRun);
    expect((el as any)._activeExportRun?.id).toBe("exp-1");

    // First poll hits a definitive 404 -> MUST stop polling rather than looping forever, and say why
    await vi.advanceTimersByTimeAsync(1500);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);
    expect((el as any)._errorMessage).toBe("Not found");

    await vi.advanceTimersByTimeAsync(6000);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);

    // Start another export and verify store switch clears active run & stops polling immediately
    apiMocks.getDataSyncRun.mockClear();
    apiMocks.getDataSyncRun.mockResolvedValue({ data: exportRun });
    await (el as any)._startExport();
    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect((el as any)._activeExportRun).toBeNull();

    await vi.advanceTimersByTimeAsync(4500);
    expect(apiMocks.getDataSyncRun).not.toHaveBeenCalled();

    el.disconnectedCallback();
  });

  it("reloads history-view and migration-hub when active store changes", async () => {
    const historyEl = new MerchelloDataSyncHistoryViewElement();
    historyEl.connectedCallback();
    await vi.waitFor(() => expect(apiMocks.getDataSyncRuns).toHaveBeenCalledTimes(1));
    (historyEl as any)._expandedRunId = "run-a";

    const hubEl = new MerchelloDataSyncMigrationHubElement();
    hubEl.connectedCallback();
    await vi.waitFor(() => expect(apiMocks.getDataSyncOverview).toHaveBeenCalledTimes(1));

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));

    await vi.waitFor(() => expect(apiMocks.getDataSyncRuns).toHaveBeenCalledTimes(2));
    await vi.waitFor(() => expect(apiMocks.getDataSyncOverview).toHaveBeenCalledTimes(2));
    expect((historyEl as any)._expandedRunId).toBeNull();

    historyEl.disconnectedCallback();
    hubEl.disconnectedCallback();
  });
});

interface PolledRun {
  id: string;
  status: DataSyncRunStatus;
  entityType: DataSyncEntityType;
  entityTypeLabel: string;
}

interface RunPollResult {
  data?: PolledRun;
  error?: Error;
  statusCode?: number;
}

interface PollingHost {
  /** Starts a run through the element's real start handler, which begins its 1.5s status polling. */
  start(run: PolledRun): Promise<void>;
  activeRun(): PolledRun | null;
  errorMessage(): string | null;
  dispose(): void;
}

interface ExportViewPollingAccess {
  _activeExportRun: PolledRun | null;
  _errorMessage: string | null;
  _startExport(): Promise<void>;
}

interface ImportWorkbenchPollingAccess {
  _activeRun: PolledRun | null;
  _errorMessage: string | null;
  _commitImport(): Promise<void>;
  _handleFileSelected(file: File | null): Promise<void>;
}

function createExportViewPollingHost(): PollingHost {
  const el = new MerchelloDataSyncExportViewElement();
  el.connectedCallback();
  const access = el as unknown as ExportViewPollingAccess;
  return {
    start: async (run) => {
      apiMocks.startDataSyncExport.mockResolvedValueOnce({ data: run });
      await access._startExport();
    },
    activeRun: () => access._activeExportRun,
    errorMessage: () => access._errorMessage,
    dispose: () => el.disconnectedCallback(),
  };
}

function createImportWorkbenchPollingHost(): PollingHost {
  const el = new MerchelloDataSyncImportWorkbenchElement();
  el.connectedCallback();
  const access = el as unknown as ImportWorkbenchPollingAccess;
  observedCallbacks.get(studioContextMock.activeSession)!({
    id: "sess-poll",
    entityType: DataSyncEntityType.Products,
    sourceAdapterAlias: "shopify-csv",
    columnMappings: [],
  });
  return {
    start: async (run) => {
      apiMocks.commitDataSyncSession.mockResolvedValueOnce({ data: run });
      await access._commitImport();
    },
    activeRun: () => access._activeRun,
    errorMessage: () => access._errorMessage,
    dispose: () => el.disconnectedCallback(),
  };
}

function createRun(id: string, status: DataSyncRunStatus = DataSyncRunStatus.Running): PolledRun {
  return { id, status, entityType: DataSyncEntityType.Products, entityTypeLabel: "Products" };
}

function createDeferredPoll(): { promise: Promise<RunPollResult>; resolve: (value: RunPollResult) => void } {
  let resolve!: (value: RunPollResult) => void;
  const promise = new Promise<RunPollResult>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

const POLL_INTERVAL_MS = 1500;
const MAX_CONSECUTIVE_POLL_FAILURES = 5;

describe.each([
  ["export view", createExportViewPollingHost],
  ["import workbench", createImportWorkbenchPollingHost],
])("F4: data-sync %s run polling resilience", (_name, createHost) => {
  let host: PollingHost;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
    observedCallbacks.clear();
    storeState.activeStoreId = "store-a";
    apiMocks.getWarehousesList.mockResolvedValue({ data: [] });
    apiMocks.getTaxGroups.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncPresets.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncRun.mockReset();
    apiMocks.startDataSyncExport.mockReset();
    apiMocks.commitDataSyncSession.mockReset();
    host = createHost();
  });

  afterEach(() => {
    host.dispose();
    vi.useRealTimers();
  });

  it("keeps polling after a transient failure and picks up the completed run", async () => {
    apiMocks.getDataSyncRun
      .mockResolvedValueOnce({ error: new Error("HTTP 502: Bad Gateway"), statusCode: 502 })
      .mockResolvedValueOnce({ data: createRun("run-1", DataSyncRunStatus.Completed) });

    await host.start(createRun("run-1"));

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);
    expect(host.activeRun()?.status).toBe(DataSyncRunStatus.Running);
    expect(host.errorMessage()).toBeNull();

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(2);
    expect(host.activeRun()?.status).toBe(DataSyncRunStatus.Completed);
    expect(host.errorMessage()).toBeNull();

    // Terminal status ends polling
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * 4);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(2);
  });

  it("does not let a stale in-flight response for a previous run stop the new run's polling", async () => {
    const staleRunA = createDeferredPoll();
    apiMocks.getDataSyncRun.mockImplementation((runId: string) =>
      runId === "run-a"
        ? staleRunA.promise
        : Promise.resolve({ data: createRun("run-b", DataSyncRunStatus.Completed) }),
    );

    await host.start(createRun("run-a"));
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);
    expect(apiMocks.getDataSyncRun).toHaveBeenLastCalledWith("run-a");

    // Run B starts while run A's poll is still in flight; the late answer for A must be ignored.
    await host.start(createRun("run-b"));
    staleRunA.resolve({ data: createRun("run-a", DataSyncRunStatus.Failed) });
    await vi.advanceTimersByTimeAsync(0);
    expect(host.activeRun()).toMatchObject({ id: "run-b", status: DataSyncRunStatus.Running });

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenLastCalledWith("run-b");
    expect(host.activeRun()).toMatchObject({ id: "run-b", status: DataSyncRunStatus.Completed });
  });

  it("gives up with an error message only after repeated consecutive failures", async () => {
    apiMocks.getDataSyncRun.mockResolvedValue({
      error: new Error("HTTP 503: Service Unavailable"),
      statusCode: 503,
    });

    await host.start(createRun("run-1"));

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * (MAX_CONSECUTIVE_POLL_FAILURES - 1));
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(MAX_CONSECUTIVE_POLL_FAILURES - 1);
    expect(host.errorMessage()).toBeNull();

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(MAX_CONSECUTIVE_POLL_FAILURES);
    expect(host.errorMessage()).toBe("HTTP 503: Service Unavailable");

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * 4);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(MAX_CONSECUTIVE_POLL_FAILURES);
  });

  it("resets the failure count after a successful poll", async () => {
    const failure: RunPollResult = { error: new Error("HTTP 502: Bad Gateway"), statusCode: 502 };
    const stillRunning: RunPollResult = { data: createRun("run-1") };
    for (let i = 0; i < MAX_CONSECUTIVE_POLL_FAILURES - 1; i++) {
      apiMocks.getDataSyncRun.mockResolvedValueOnce(failure);
    }
    apiMocks.getDataSyncRun.mockResolvedValueOnce(stillRunning);
    for (let i = 0; i < MAX_CONSECUTIVE_POLL_FAILURES - 1; i++) {
      apiMocks.getDataSyncRun.mockResolvedValueOnce(failure);
    }
    apiMocks.getDataSyncRun.mockResolvedValue({ data: createRun("run-1", DataSyncRunStatus.Completed) });

    await host.start(createRun("run-1"));
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * (MAX_CONSECUTIVE_POLL_FAILURES * 2));

    expect(host.errorMessage()).toBeNull();
    expect(host.activeRun()?.status).toBe(DataSyncRunStatus.Completed);
  });

  it.each([403, 404])("stops immediately with an error message on a definitive %i", async (statusCode) => {
    apiMocks.getDataSyncRun.mockResolvedValue({ error: new Error(`HTTP ${statusCode}`), statusCode });

    await host.start(createRun("run-1"));
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);
    expect(host.errorMessage()).toBe(`HTTP ${statusCode}`);

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * 4);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);
  });
});

describe("F4: data-sync import workbench stops polling a run that is no longer active", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
    observedCallbacks.clear();
    apiMocks.getWarehousesList.mockResolvedValue({ data: [] });
    apiMocks.getTaxGroups.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncPresets.mockResolvedValue({ data: [] });
    apiMocks.getDataSyncRun.mockReset();
    apiMocks.commitDataSyncSession.mockReset();
    apiMocks.uploadDataSyncSession.mockReset();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("ends the orphaned timer when a new file replaces the session while the old run is still polling", async () => {
    const el = new MerchelloDataSyncImportWorkbenchElement();
    el.connectedCallback();
    const access = el as unknown as ImportWorkbenchPollingAccess;
    observedCallbacks.get(studioContextMock.activeSession)!({
      id: "sess-old",
      entityType: DataSyncEntityType.Products,
      sourceAdapterAlias: "shopify-csv",
      columnMappings: [],
    });

    apiMocks.commitDataSyncSession.mockResolvedValue({ data: createRun("run-old") });
    apiMocks.getDataSyncRun.mockResolvedValue({ data: createRun("run-old") });
    await access._commitImport();
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(1);

    apiMocks.uploadDataSyncSession.mockResolvedValue({
      data: {
        id: "sess-new",
        entityType: DataSyncEntityType.Products,
        sourceAdapterAlias: "shopify-csv",
        columnMappings: [],
        totalRows: 1,
        fileHealth: { detectedEncoding: "UTF-8" },
      },
    });
    await access._handleFileSelected(new File(["sku"], "products.csv", { type: "text/csv" }));
    expect(access._activeRun).toBeNull();

    // The next tick still asks about run-old once, sees it is no longer active, and stops for good.
    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(2);
    expect(access._activeRun).toBeNull();

    await vi.advanceTimersByTimeAsync(POLL_INTERVAL_MS * 4);
    expect(apiMocks.getDataSyncRun).toHaveBeenCalledTimes(2);

    el.disconnectedCallback();
  });
});
