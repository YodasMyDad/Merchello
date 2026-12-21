import { beforeEach, describe, expect, it, vi } from "vitest";

const { queryAuditTrail, getAuditTrailFilterOptions, exportAuditTrail } = vi.hoisted(() => ({
  queryAuditTrail: vi.fn(),
  getAuditTrailFilterOptions: vi.fn(),
  exportAuditTrail: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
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

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    queryAuditTrail,
    getAuditTrailFilterOptions,
    exportAuditTrail,
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ defaultPaginationPageSize: 50 }),
}));

vi.mock("@audit-trail/modals/audit-entry-detail-modal.token.js", () => ({
  MERCHELLO_AUDIT_ENTRY_DETAIL_MODAL: Symbol("MERCHELLO_AUDIT_ENTRY_DETAIL_MODAL"),
}));

vi.mock("@shared/components/pagination.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloAuditTrailListElement } from "@audit-trail/components/audit-trail-list.element.js";
import { AuditAction } from "@audit-trail/types/audit-trail.types.js";
import { getAuditEntityHref } from "@shared/utils/navigation.js";

describe("audit trail list element", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    queryAuditTrail.mockResolvedValue({
      data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 0, hasPreviousPage: false, hasNextPage: false },
    });
    getAuditTrailFilterOptions.mockResolvedValue({
      data: { entityTypes: ["Order", "Product"], sources: ["Backoffice", "ApiKey"] },
    });
  });

  it("builds UTC date range and action filters for audit queries", () => {
    const element = new MerchelloAuditTrailListElement();
    const state = element as unknown as {
      _searchTerm: string;
      _entityType: string;
      _actionFilter: string;
      _sourceFilter: string;
      _fromDate: string;
      _toDate: string;
      _correlationId: string;
      _buildQueryParams(): Record<string, unknown>;
    };

    state._searchTerm = "INV-1001";
    state._entityType = "Order";
    state._actionFilter = String(AuditAction.StatusChanged);
    state._sourceFilter = "ApiKey";
    state._fromDate = "2026-12-01";
    state._toDate = "2026-12-19";
    state._correlationId = "11111111-1111-1111-1111-111111111111";

    const params = state._buildQueryParams();
    expect(params).toMatchObject({
      searchTerm: "INV-1001",
      entityType: "Order",
      action: AuditAction.StatusChanged,
      source: "ApiKey",
      fromDate: new Date(2026, 11, 1, 0, 0, 0, 0).toISOString(),
      toDate: new Date(2026, 11, 19, 23, 59, 59, 999).toISOString(),
      correlationId: "11111111-1111-1111-1111-111111111111",
    });
  });

  it("resolves navigable entity hrefs cleanly for audited entities", () => {
    expect(getAuditEntityHref("Invoice", "inv-1")).toContain("edit/orders/inv-1");
    expect(getAuditEntityHref("Order", "ord-1", "Invoice", "inv-1")).toContain("edit/orders/inv-1");
    expect(getAuditEntityHref("Product", "prod-1", "ProductRoot", "root-1")).toContain("edit/products/root-1");
    expect(getAuditEntityHref("Product", "prod-1")).toBeNull();
    expect(getAuditEntityHref("Customer", "cust-1")).toContain("edit/customers/customer/cust-1");
    expect(getAuditEntityHref("CommerceApiKey", "key-1")).toContain("edit/api-keys");
    expect(getAuditEntityHref("UnknownEntity", "abc")).toBeNull();
  });

  it("parses searchTerm and entityType query parameters on connect", () => {
    window.history.replaceState({}, "", "?searchTerm=INV-2042&entityType=Invoice");
    const element = new MerchelloAuditTrailListElement();
    element.connectedCallback();

    const state = element as unknown as {
      _searchTerm: string;
      _entityType: string;
      _buildQueryParams(): Record<string, unknown>;
    };

    expect(state._searchTerm).toBe("INV-2042");
    expect(state._entityType).toBe("Invoice");
    expect(state._buildQueryParams()).toMatchObject({
      searchTerm: "INV-2042",
      entityType: "Invoice",
    });

    element.disconnectedCallback();
    window.history.replaceState({}, "", window.location.pathname);
  });
});
