import { MerchelloApi } from "@api/merchello-api.js";
import type {
  CurrentUserPermissionsDto,
  EffectiveRefundCap,
} from "@permissions/types/permissions.types.js";

type PermissionsListener = (permissions: CurrentUserPermissionsDto) => void;

const defaultPermissions: CurrentUserPermissionsDto = {
  hasSectionAccess: false,
  isAdmin: false,
  enforcementMode: "Enforce",
  permissions: [],
  canRefund: false,
  isRefundUnlimited: false,
  maxRefundAmount: null,
  enforceRefundCapPerInvoice: false,
  storeCurrencyCode: "USD",
  storeCurrencySymbol: "$",
};

let cachedPermissions: CurrentUserPermissionsDto | null = null;
let cachedPermissionSet: Set<string> = new Set();
let loadingPromise: Promise<CurrentUserPermissionsDto> | null = null;
let requestGeneration = 0;
let currentUserUnique: string | null = null;
const listeners = new Set<PermissionsListener>();

function normalizePermissions(
  raw: Partial<CurrentUserPermissionsDto> | null | undefined,
): CurrentUserPermissionsDto {
  if (!raw) {
    return { ...defaultPermissions, permissions: [] };
  }

  return {
    ...defaultPermissions,
    ...raw,
    permissions: Array.isArray(raw.permissions) ? [...raw.permissions] : [],
  };
}

function buildPermissionSet(permissions: string[]): Set<string> {
  return new Set(permissions.map((p) => p.toLowerCase()));
}

function notifyListeners(permissions: CurrentUserPermissionsDto): void {
  listeners.forEach((listener) => {
    try {
      listener(permissions);
    } catch {
      // Keep other subscribers unaffected if one throws.
    }
  });
}

/**
 * Fetches and caches the current backoffice user's effective Merchello permissions.
 */
export async function getCurrentUserPermissions(
  forceRefresh = false,
): Promise<CurrentUserPermissionsDto> {
  if (cachedPermissions && !forceRefresh) {
    return cachedPermissions;
  }

  if (loadingPromise && !forceRefresh) {
    return loadingPromise;
  }

  const generation = ++requestGeneration;
  let currentPromise: Promise<CurrentUserPermissionsDto> | undefined;
  currentPromise = (async () => {
    try {
      const { data, error } = await MerchelloApi.getCurrentUserPermissions();
      if (error || !data) {
        return cachedPermissions ?? { ...defaultPermissions, permissions: [] };
      }

      if (generation !== requestGeneration) {
        return cachedPermissions ?? normalizePermissions(data);
      }

      const normalized = normalizePermissions(data);
      cachedPermissions = normalized;
      cachedPermissionSet = buildPermissionSet(normalized.permissions);
      notifyListeners(normalized);
      return normalized;
    } finally {
      if (loadingPromise === currentPromise) {
        loadingPromise = null;
      }
    }
  })();

  loadingPromise = currentPromise;
  return currentPromise;
}

/**
 * Forces a fresh fetch of permissions from the server and notifies subscribers.
 */
export async function refreshPermissions(): Promise<CurrentUserPermissionsDto> {
  return getCurrentUserPermissions(true);
}

/**
 * Preloads permissions in the background.
 */
export function preloadPermissions(): void {
  void getCurrentUserPermissions();
}

/**
 * Updates the tracked Umbraco user identifier and invalidates cached permissions if the user changed.
 */
export function setCurrentPermissionsUserId(userId: string | null | undefined): void {
  const normalized = userId?.trim() || null;
  if (normalized === currentUserUnique) {
    return;
  }

  const hadPreviousUser = currentUserUnique !== null;
  currentUserUnique = normalized;

  if (hadPreviousUser || cachedPermissions !== null) {
    requestGeneration++;
    cachedPermissions = null;
    cachedPermissionSet = new Set();
    loadingPromise = null;
    if (normalized) {
      void getCurrentUserPermissions(true);
    } else {
      notifyListeners({ ...defaultPermissions, permissions: [] });
    }
  }
}

/**
 * Returns the currently tracked Umbraco user identifier (for user-scoped caches).
 */
export function getCurrentPermissionsUserId(): string | null {
  return currentUserUnique;
}

/**
 * Applies a known permissions snapshot (useful for tests or immediate state sync).
 */
export function applyCurrentUserPermissions(
  permissions: Partial<CurrentUserPermissionsDto>,
): CurrentUserPermissionsDto {
  requestGeneration++;
  loadingPromise = null;
  const merged = normalizePermissions({ ...(cachedPermissions ?? defaultPermissions), ...permissions });
  cachedPermissions = merged;
  cachedPermissionSet = buildPermissionSet(merged.permissions);
  notifyListeners(merged);
  return merged;
}

/**
 * Subscribes to permission updates. Invokes immediately if permissions are already loaded.
 */
export function subscribePermissions(listener: PermissionsListener): () => void {
  listeners.add(listener);
  if (cachedPermissions) {
    listener(cachedPermissions);
  }
  return () => {
    listeners.delete(listener);
  };
}

/**
 * Returns whether permissions have been fetched at least once.
 */
export function arePermissionsLoaded(): boolean {
  return cachedPermissions !== null;
}

/**
 * Synchronously checks whether the current user has a specific Merchello permission verb.
 */
export function hasPermission(verb: string): boolean {
  if (!cachedPermissions || !cachedPermissions.hasSectionAccess) {
    return false;
  }

  if (cachedPermissions.isAdmin) {
    return true;
  }

  return cachedPermissionSet.has(verb.toLowerCase());
}

/**
 * Synchronously checks whether the current user is an Administrator (the server's `IsAdministrator`),
 * for actions the server restricts to Administrators regardless of granular verbs.
 */
export function isCurrentUserAdmin(): boolean {
  return cachedPermissions?.hasSectionAccess === true && cachedPermissions.isAdmin;
}

/**
 * Synchronously checks whether the current user has any of the supplied Merchello permission verbs.
 */
export function hasAnyPermission(verbs: readonly string[]): boolean {
  if (verbs.length === 0) {
    return false;
  }

  return verbs.some((verb) => hasPermission(verb));
}

/**
 * Synchronously checks whether the current user has all of the supplied Merchello permission verbs.
 */
export function hasAllPermissions(verbs: readonly string[]): boolean {
  if (verbs.length === 0) {
    return false;
  }

  return verbs.every((verb) => hasPermission(verb));
}

/**
 * Returns the current user's effective refund cap metadata.
 */
export function getEffectiveRefundCap(): EffectiveRefundCap {
  const source = cachedPermissions ?? defaultPermissions;
  return {
    canRefund: source.canRefund,
    isUnlimited: source.isRefundUnlimited,
    maxRefundAmount: source.maxRefundAmount,
    enforcePerInvoiceCumulative: source.enforceRefundCapPerInvoice,
    storeCurrencyCode: source.storeCurrencyCode,
    storeCurrencySymbol: source.storeCurrencySymbol,
  };
}

/**
 * Checks whether a store-currency refund amount is within the current user's effective refund cap.
 */
export function isRefundWithinCap(
  amountInStoreCurrency: number,
  existingRefundedOnInvoiceInStoreCurrency = 0,
): boolean {
  const cap = getEffectiveRefundCap();
  if (!cap.canRefund) {
    return false;
  }

  if (cap.isUnlimited || cap.maxRefundAmount === null) {
    return true;
  }

  const effectiveAmount = cap.enforcePerInvoiceCumulative
    ? amountInStoreCurrency + existingRefundedOnInvoiceInStoreCurrency
    : amountInStoreCurrency;

  return effectiveAmount <= cap.maxRefundAmount;
}

/**
 * Resets cached permissions and listeners (primarily for unit tests).
 */
export function resetPermissionsCache(): void {
  requestGeneration++;
  cachedPermissions = null;
  cachedPermissionSet = new Set();
  loadingPromise = null;
  currentUserUnique = null;
  listeners.clear();
}
