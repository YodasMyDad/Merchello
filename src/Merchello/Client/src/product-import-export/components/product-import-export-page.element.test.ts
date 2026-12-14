import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  validateProductImport: vi.fn(),
  startProductImport: vi.fn(),
  startProductExport: vi.fn(),
}));

const permState = vi.hoisted(() => ({
  granted: new Set<string>(["Merchello.Catalog.Write"]),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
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
    state: () => (_proto: unknown, _key: string) => {},
    query: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn(),
  subscribePermissions: () => () => {},
  hasPermission: (verb: string) => permState.granted.has(verb),
  hasAnyPermission: (verbs: readonly string[]) => verbs.some((v) => permState.granted.has(v)),
  hasAllPermissions: (verbs: readonly string[]) => verbs.every((v) => permState.granted.has(v)),
}));

vi.mock("@product-import-export/components/product-sync-runs-list.element.js", () => ({}));

import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { DataSyncDirection, DataSyncEntityType } from "@product-import-export/types/data-sync.types.js";
import {
  canCancelDataSyncRun,
  canExportDataSyncEntity,
  canImportDataSyncEntity,
  canRevertDataSyncEntity,
} from "@product-import-export/utils/data-sync-helpers.js";
import {
  ProductSyncProfile,
} from "@product-import-export/types/product-import-export.types.js";
import { MerchelloProductImportExportPageElement } from "@product-import-export/components/product-import-export-page.element.js";

describe("product import/export page", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    permState.granted = new Set<string>([MERCHELLO_PERMISSIONS.catalogWrite]);
    apiMocks.validateProductImport.mockResolvedValue({ data: { isValid: true, errorCount: 0, warningCount: 0, rowCount: 1, distinctHandleCount: 1, issues: [] } });
    apiMocks.startProductImport.mockResolvedValue({ data: { id: "run-1" } });
    apiMocks.startProductExport.mockResolvedValue({ data: { id: "run-2" } });
  });

  it("blocks import start when validation has errors", async () => {
    const element = new MerchelloProductImportExportPageElement();
    (element as any)._selectedFile = new File(["csv"], "products.csv", { type: "text/csv" });
    (element as any)._validationResult = {
      isValid: false,
      rowCount: 1,
      distinctHandleCount: 1,
      warningCount: 0,
      errorCount: 1,
      issues: [],
    };
    (element as any)._importProfile = ProductSyncProfile.ShopifyStrict;

    await (element as any)._startImport();

    expect(apiMocks.startProductImport).not.toHaveBeenCalled();
  });

  it("calls export start endpoint with selected profile", async () => {
    const element = new MerchelloProductImportExportPageElement();
    (element as any)._exportProfile = ProductSyncProfile.MerchelloExtended;

    await (element as any)._startExport();

    expect(apiMocks.startProductExport).toHaveBeenCalledWith({
      profile: ProductSyncProfile.MerchelloExtended,
    });
  });

  it("S13-03: blocks product import/export mutations and data sync entity actions for Catalog.Read-only users", async () => {
    permState.granted = new Set<string>([MERCHELLO_PERMISSIONS.catalogRead]);

    const element = new MerchelloProductImportExportPageElement();
    (element as any)._selectedFile = new File(["csv"], "products.csv", { type: "text/csv" });
    (element as any)._validationResult = { isValid: true, rowCount: 1, distinctHandleCount: 1, warningCount: 0, errorCount: 0, issues: [] };

    await (element as any)._validateImport();
    await (element as any)._startImport();
    await (element as any)._startExport();

    expect(apiMocks.validateProductImport).not.toHaveBeenCalled();
    expect(apiMocks.startProductImport).not.toHaveBeenCalled();
    expect(apiMocks.startProductExport).not.toHaveBeenCalled();

    const perms = new MerchelloPermissionsController({
      addController: () => {},
      removeController: () => {},
      requestUpdate: () => {},
      updateComplete: Promise.resolve(true),
    });
    expect(canImportDataSyncEntity(perms, DataSyncEntityType.Products)).toBe(false);
    expect(canExportDataSyncEntity(perms, DataSyncEntityType.Products)).toBe(false);
    expect(canRevertDataSyncEntity(perms, DataSyncEntityType.Products)).toBe(false);
    expect(canCancelDataSyncRun(perms, DataSyncEntityType.Orders, DataSyncDirection.Import)).toBe(false);

    permState.granted = new Set<string>([
      MERCHELLO_PERMISSIONS.ordersRead,
      MERCHELLO_PERMISSIONS.ordersWrite,
      MERCHELLO_PERMISSIONS.customersExport,
      MERCHELLO_PERMISSIONS.ordersDelete,
    ]);
    expect(canImportDataSyncEntity(perms, DataSyncEntityType.Orders)).toBe(true);
    expect(canExportDataSyncEntity(perms, DataSyncEntityType.Orders)).toBe(true);
    expect(canRevertDataSyncEntity(perms, DataSyncEntityType.Orders)).toBe(true);
    expect(canImportDataSyncEntity(perms, DataSyncEntityType.Shipping)).toBe(false);
    expect(canExportDataSyncEntity(perms, DataSyncEntityType.Shipping)).toBe(false);

    permState.granted = new Set<string>([
      MERCHELLO_PERMISSIONS.settingsRead,
      MERCHELLO_PERMISSIONS.settingsWrite,
    ]);
    expect(canImportDataSyncEntity(perms, DataSyncEntityType.Shipping)).toBe(true);
    expect(canExportDataSyncEntity(perms, DataSyncEntityType.Shipping)).toBe(true);
    expect(canRevertDataSyncEntity(perms, DataSyncEntityType.Shipping)).toBe(true);
  });
});
