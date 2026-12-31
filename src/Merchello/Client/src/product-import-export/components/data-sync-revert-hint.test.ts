import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import "@product-import-export/components/data-sync-history-view.element.js";
import type { MerchelloDataSyncHistoryViewElement } from "@product-import-export/components/data-sync-history-view.element.js";
import { DataSyncDirection, DataSyncEntityType, type DataSyncRunDto } from "@product-import-export/types/data-sync.types.js";

describe("Reverting an import", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = (() => ({ setFormValue: vi.fn(), setValidity: vi.fn() })) as never;
    vi.stubGlobal("SVGAElement", class {});
    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    document.body.innerHTML = "";
  });

  it("says before the confirmation that updated records are not restored", async () => {
    const run = {
      id: "run-1",
      direction: DataSyncDirection.Import,
      entityType: DataSyncEntityType.Products,
      canRevert: true,
      itemsUpdated: 3,
      progressPercent: 100,
      statusLabel: "Completed",
      statusCssClass: "positive",
      dateCreatedUtc: "2026-12-01T10:00:00Z",
    } as unknown as DataSyncRunDto;
    vi.spyOn(MerchelloApi, "getDataSyncRuns").mockResolvedValue({
      data: { items: [run], pageIndex: 1, totalPages: 1, totalItems: 1, hasPreviousPage: false, hasNextPage: false },
    } as never);
    const element = document.createElement("merchello-data-sync-history-view") as MerchelloDataSyncHistoryViewElement;
    document.body.appendChild(element);
    await settle(element);
    expect(element.shadowRoot?.querySelector(".revert-hint")).toBeNull();

    (element.shadowRoot?.querySelector('uui-button[label="Revert imported run"]') as HTMLElement).click();
    await settle(element);

    expect(element.shadowRoot?.querySelector(".revert-hint")?.textContent).toContain(
      "Records that the import only updated keep their imported values",
    );
  });
});

async function settle(element: { updateComplete: Promise<boolean> }): Promise<void> {
  for (let i = 0; i < 4; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
    await element.updateComplete;
  }
}
