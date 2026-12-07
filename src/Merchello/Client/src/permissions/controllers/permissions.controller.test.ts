import { afterEach, describe, expect, it, vi } from "vitest";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import type { ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";

function createMockHost(): ReactiveControllerHost & {
  requestUpdate: ReturnType<typeof vi.fn>;
  addController: ReturnType<typeof vi.fn>;
  removeController: ReturnType<typeof vi.fn>;
} {
  return {
    addController: vi.fn(),
    removeController: vi.fn(),
    requestUpdate: vi.fn(),
    updateComplete: Promise.resolve(true),
  };
}

describe("MerchelloPermissionsController", () => {
  afterEach(() => {
    resetPermissionsCache();
    vi.restoreAllMocks();
  });

  it("evaluates single, any, and all permissions against the store and triggers host updates", () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      enforcementMode: "Strict",
      permissions: [MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.ordersFulfil],
      canRefund: false,
      isRefundUnlimited: false,
      maxRefundAmount: null,
      enforceRefundCapPerInvoice: false,
      storeCurrencyCode: "USD",
      storeCurrencySymbol: "$",
    });

    const host = createMockHost();
    const controller = new MerchelloPermissionsController(host);
    expect(host.addController).toHaveBeenCalledWith(controller);

    controller.hostConnected();
    // subscribePermissions invokes immediately when cached permissions are already loaded
    expect(host.requestUpdate).toHaveBeenCalledTimes(1);
    expect(controller.has(MERCHELLO_PERMISSIONS.ordersFulfil)).toBe(true);
    expect(controller.has(MERCHELLO_PERMISSIONS.ordersDelete)).toBe(false);
    expect(controller.hasAny([MERCHELLO_PERMISSIONS.ordersWrite, MERCHELLO_PERMISSIONS.ordersFulfil])).toBe(true);
    expect(controller.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport])).toBe(false);

    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      enforcementMode: "Strict",
      permissions: [],
      canRefund: true,
      isRefundUnlimited: true,
      maxRefundAmount: null,
      enforceRefundCapPerInvoice: false,
      storeCurrencyCode: "USD",
      storeCurrencySymbol: "$",
    });

    expect(host.requestUpdate).toHaveBeenCalledTimes(2);
    expect(controller.has(MERCHELLO_PERMISSIONS.ordersDelete)).toBe(true);
    expect(controller.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport])).toBe(true);

    controller.hostDisconnected();
    applyCurrentUserPermissions({
      hasSectionAccess: false,
      isAdmin: false,
      permissions: [],
    });
    expect(host.requestUpdate).toHaveBeenCalledTimes(2);
  });
});
