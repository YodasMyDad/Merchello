import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getCurrentUserPermissionsMock = vi.fn();

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getCurrentUserPermissions: (...args: unknown[]) => getCurrentUserPermissionsMock(...args),
  },
}));

import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  applyCurrentUserPermissions,
  getCurrentPermissionsUserId,
  getCurrentUserPermissions,
  getEffectiveRefundCap,
  hasAllPermissions,
  hasAnyPermission,
  hasPermission,
  isRefundWithinCap,
  resetPermissionsCache,
  setCurrentPermissionsUserId,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";

describe("permissions store", () => {
  beforeEach(() => {
    resetPermissionsCache();
    getCurrentUserPermissionsMock.mockReset();
  });

  afterEach(() => {
    resetPermissionsCache();
  });

  it("evaluates verbs case-insensitively and handles admin bypass", () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersRead],
    });

    expect(hasPermission("merchello.orders.read")).toBe(true);
    expect(hasPermission(MERCHELLO_PERMISSIONS.paymentsRefund)).toBe(false);
    expect(hasAnyPermission([MERCHELLO_PERMISSIONS.settingsWrite, MERCHELLO_PERMISSIONS.ordersRead])).toBe(true);
    expect(hasAllPermissions([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersRead])).toBe(true);
    expect(hasAllPermissions([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersErase])).toBe(false);

    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      permissions: [],
    });
    expect(hasPermission(MERCHELLO_PERMISSIONS.settingsWrite)).toBe(true);
  });

  it("enforces store-currency refund cap including cumulative per-invoice check", () => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: false,
      permissions: [MERCHELLO_PERMISSIONS.paymentsRefund],
      canRefund: true,
      isRefundUnlimited: false,
      maxRefundAmount: 100,
      enforceRefundCapPerInvoice: true,
      storeCurrencyCode: "GBP",
      storeCurrencySymbol: "£",
    });

    const cap = getEffectiveRefundCap();
    expect(cap.canRefund).toBe(true);
    expect(cap.maxRefundAmount).toBe(100);
    expect(cap.enforcePerInvoiceCumulative).toBe(true);

    expect(isRefundWithinCap(40, 50)).toBe(true);
    expect(isRefundWithinCap(60, 50)).toBe(false);
  });

  it("notifies subscribers and invalidates cache when user switches", async () => {
    getCurrentUserPermissionsMock.mockResolvedValue({
      data: {
        hasSectionAccess: true,
        isAdmin: false,
        enforcementMode: "Enforce",
        permissions: [MERCHELLO_PERMISSIONS.catalogRead],
        canRefund: false,
        isRefundUnlimited: false,
        maxRefundAmount: null,
        enforceRefundCapPerInvoice: false,
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
      },
    });

    const listener = vi.fn();
    const unsubscribe = subscribePermissions(listener);

    setCurrentPermissionsUserId("user-1");
    expect(getCurrentPermissionsUserId()).toBe("user-1");

    await getCurrentUserPermissions();
    expect(hasPermission(MERCHELLO_PERMISSIONS.catalogRead)).toBe(true);
    expect(listener).toHaveBeenCalledTimes(1);
    expect(getCurrentUserPermissionsMock).toHaveBeenCalledTimes(1);

    setCurrentPermissionsUserId("user-2");
    expect(getCurrentPermissionsUserId()).toBe("user-2");
    expect(getCurrentUserPermissionsMock).toHaveBeenCalledTimes(2);

    unsubscribe();
  });
});
