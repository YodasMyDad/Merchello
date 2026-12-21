import { describe, expect, it } from "vitest";
import { firstValueFrom } from "@umbraco-cms/backoffice/external/rxjs";

import { vi } from "vitest";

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
    routes: Array<{ path?: string; redirectTo?: string }> = [];
    setRoutes(routes: Array<{ path?: string; redirectTo?: string }>): void {
      this.routes = routes;
    }
    getRoutes(): Array<{ path?: string; redirectTo?: string }> {
      return this.routes;
    }
  },
}));

vi.mock("@tree/services/tree-expansion.controller.js", () => ({
  MerchelloTreeExpansionController: class {
    constructor(_host: unknown, _entityType: string, _unique: string) {}
  },
}));

import { MerchelloInventoryWorkspaceContext } from "@inventory/contexts/inventory-workspace.context.js";

describe("Phase 8: MerchelloInventoryWorkspaceContext", () => {
  it("exposes reactive unique observable and catch-all redirect route", async () => {
    const context = new MerchelloInventoryWorkspaceContext({} as never);
    expect(context.getUnique()).toBe("inventory");
    expect(await firstValueFrom(context.unique)).toBe("inventory");

    const routes = context.routes.getRoutes() as Array<{ path?: string; redirectTo?: string }>;
    expect(routes.some((r) => r.path === "**" && r.redirectTo === "edit/inventory")).toBe(true);
  });
});
