import { MerchelloApi } from "@api/merchello-api.js";
import { refreshStoreSettings } from "@api/store-settings.js";
import { refreshPermissions } from "@permissions/services/permissions.store.js";
import type { AccessibleStoresResponseDto, StoreSummaryDto } from "@stores/types/store.types.js";

export const ACTIVE_STORE_STORAGE_KEY = "merchello.activeStoreId";
/** The user who chose the stored store. Another user who signs in on the same tab starts without it. */
export const ACTIVE_STORE_USER_STORAGE_KEY = "merchello.activeStoreUserId";
export const MERCHELLO_STORE_CHANGED_EVENT = "merchello:store-changed";
/** Follows every switch, also one that failed. Until then a page may be left without asking about unsaved edits. */
export const MERCHELLO_STORE_SWITCH_FINISHED_EVENT = "merchello:store-switch-finished";
export const ALL_STORES_TOKEN = "all";

export interface ActiveStoreState {
  loaded: boolean;
  isMultiStore: boolean;
  canSwitchStores: boolean;
  canViewAllStores: boolean;
  defaultStoreId: string | null;
  activeStoreId: string | undefined;
  activeStore: StoreSummaryDto | null;
  stores: StoreSummaryDto[];
}

type ActiveStoreListener = (state: ActiveStoreState) => void;

let cachedResponse: AccessibleStoresResponseDto | null = null;
let activeStoreId: string | undefined = undefined;
let loadingPromise: Promise<ActiveStoreState> | null = null;
let requestGeneration = 0;
let currentUserUnique: string | null = null;
const listeners = new Set<ActiveStoreListener>();

function readStored(key: string): string | undefined {
  try {
    if (typeof window === "undefined" || !window.sessionStorage) {
      return undefined;
    }
    const raw = window.sessionStorage.getItem(key);
    return raw && raw.trim() ? raw.trim() : undefined;
  } catch {
    return undefined;
  }
}

function writeStored(key: string, value: string | undefined): void {
  try {
    if (typeof window === "undefined" || !window.sessionStorage) {
      return;
    }
    if (value && value.trim()) {
      window.sessionStorage.setItem(key, value.trim());
    } else {
      window.sessionStorage.removeItem(key);
    }
  } catch {
    // Ignore restricted sessionStorage environments.
  }
}

function readStoredStoreId(): string | undefined {
  return readStored(ACTIVE_STORE_STORAGE_KEY);
}

function writeStoredStoreId(storeId: string | undefined): void {
  writeStored(ACTIVE_STORE_STORAGE_KEY, storeId);
}

function resolveEffectiveStoreId(
  response: AccessibleStoresResponseDto | null,
  preferred: string | undefined,
): string | undefined {
  if (!response || !response.isMultiStore) {
    return undefined;
  }

  if (preferred) {
    if (preferred.toLowerCase() === ALL_STORES_TOKEN && response.canViewAllStores) {
      return ALL_STORES_TOKEN;
    }

    const matched = response.stores.find(
      (store) =>
        store.id.toLowerCase() === preferred.toLowerCase() ||
        store.storeKey.toLowerCase() === preferred.toLowerCase(),
    );
    if (matched) {
      return matched.id;
    }
  }

  return response.defaultStoreId ?? response.stores[0]?.id;
}

function buildState(): ActiveStoreState {
  const stores = cachedResponse?.stores ?? [];
  const isMultiStore = cachedResponse?.isMultiStore ?? false;
  const activeStore =
    activeStoreId && activeStoreId.toLowerCase() !== ALL_STORES_TOKEN
      ? (stores.find((s) => s.id.toLowerCase() === activeStoreId!.toLowerCase()) ?? null)
      : (stores.find((s) => s.isDefault) ?? stores[0] ?? null);

  return {
    loaded: cachedResponse !== null,
    isMultiStore,
    canSwitchStores: cachedResponse?.canSwitchStores ?? false,
    canViewAllStores: cachedResponse?.canViewAllStores ?? false,
    defaultStoreId: cachedResponse?.defaultStoreId ?? null,
    activeStoreId,
    activeStore,
    stores,
  };
}

function notifyListeners(): void {
  const snapshot = buildState();
  listeners.forEach((listener) => {
    try {
      listener(snapshot);
    } catch {
      // Isolate listener errors.
    }
  });
}

/**
 * Fetches accessible stores for the current Backoffice user and reconciles the tab-isolated active store.
 */
export async function getAccessibleStores(forceRefresh = false): Promise<ActiveStoreState> {
  if (cachedResponse && !forceRefresh) {
    return buildState();
  }

  if (loadingPromise && !forceRefresh) {
    return loadingPromise;
  }

  const generation = ++requestGeneration;
  let currentPromise: Promise<ActiveStoreState> | undefined;
  currentPromise = (async () => {
    try {
      const { data, error } = await MerchelloApi.getAccessibleStores();
      if (error || !data) {
        return buildState();
      }

      if (generation !== requestGeneration) {
        return buildState();
      }

      cachedResponse = {
        ...data,
        stores: Array.isArray(data.stores) ? [...data.stores] : [],
      };

      const candidate = activeStoreId ?? readStoredStoreId();
      const resolved = resolveEffectiveStoreId(cachedResponse, candidate);
      activeStoreId = resolved;
      if (cachedResponse.isMultiStore && resolved) {
        writeStoredStoreId(resolved);
      } else {
        writeStoredStoreId(undefined);
      }

      notifyListeners();
      return buildState();
    } finally {
      if (loadingPromise === currentPromise) {
        loadingPromise = null;
      }
    }
  })();

  loadingPromise = currentPromise;
  return currentPromise;
}

export async function refreshAccessibleStores(): Promise<ActiveStoreState> {
  return getAccessibleStores(true);
}

export function preloadAccessibleStores(): void {
  void getAccessibleStores();
}

export function getActiveStoreState(): ActiveStoreState {
  return buildState();
}

/**
 * Returns the active Backoffice store ID (or "all" for aggregate view) sent via X-Merchello-Store.
 * Returns undefined on single-store installs so legacy single-store requests remain unchanged.
 */
export function getActiveStoreId(): string | undefined {
  if (activeStoreId !== undefined) {
    return activeStoreId;
  }

  // Only honor sessionStorage prior to load if explicitly stored from a multi-store session.
  return cachedResponse && !cachedResponse.isMultiStore ? undefined : readStoredStoreId();
}

export function isMultiStoreActive(): boolean {
  return cachedResponse?.isMultiStore ?? false;
}

export function areAccessibleStoresLoaded(): boolean {
  return cachedResponse !== null;
}

/**
 * Switches the active Backoffice store for the current browser tab, refreshes store settings
 * and effective permissions (currency, store mode, refund caps), and broadcasts a window event.
 * `leavePage` runs before the switch counts as finished, to go away from a page of the previous store.
 */
export async function setActiveStore(
  storeId: string | undefined,
  leavePage?: () => void,
): Promise<ActiveStoreState> {
  if (cachedResponse) {
    const resolved = resolveEffectiveStoreId(cachedResponse, storeId);
    activeStoreId = resolved;
    writeStoredStoreId(resolved);
  } else {
    activeStoreId = storeId?.trim() || undefined;
    writeStoredStoreId(activeStoreId);
  }

  notifyListeners();
  try {
    const state = await refreshAndAnnounceStore();
    leavePage?.();
    return state;
  } finally {
    announceSwitchFinished();
  }
}

function announceSwitchFinished(): void {
  if (typeof window !== "undefined") {
    window.dispatchEvent(new CustomEvent(MERCHELLO_STORE_SWITCH_FINISHED_EVENT));
  }
}

async function refreshAndAnnounceStore(): Promise<ActiveStoreState> {
  // Refresh store-scoped settings and permissions BEFORE broadcasting the change event
  // so workspace listeners reading getStoreSettings() immediately observe the new store's
  // currency, mode, and refund caps rather than stale values from the previous store.
  await Promise.all([refreshStoreSettings(), refreshPermissions()]);

  const nextState = buildState();
  if (typeof window !== "undefined") {
    window.dispatchEvent(
      new CustomEvent(MERCHELLO_STORE_CHANGED_EVENT, {
        detail: {
          storeId: nextState.activeStoreId,
          store: nextState.activeStore,
        },
      }),
    );
  }

  return nextState;
}

export function applyAccessibleStoresSnapshot(
  response: AccessibleStoresResponseDto,
  preferredStoreId?: string,
): ActiveStoreState {
  requestGeneration++;
  loadingPromise = null;
  cachedResponse = {
    ...response,
    stores: [...response.stores],
  };
  const resolved = resolveEffectiveStoreId(cachedResponse, preferredStoreId ?? readStoredStoreId());
  activeStoreId = resolved;
  writeStoredStoreId(cachedResponse.isMultiStore ? resolved : undefined);
  notifyListeners();
  return buildState();
}

/**
 * Says who is signed in. The answer about the user can arrive before or after the one about the stores, so the first ID
 * after a page load is no sign of another user: only an ID that differs from the last known one is.
 */
export function setActiveStoreUserId(userId: string | null | undefined): void {
  const normalized = userId?.trim() || null;
  if (normalized === currentUserUnique) {
    return;
  }

  const lastKnownUser = currentUserUnique ?? readStored(ACTIVE_STORE_USER_STORAGE_KEY) ?? null;
  currentUserUnique = normalized;

  if (!normalized) {
    // The choice stays stored: whoever signs in next gets it back or loses it
    forgetLoadedStores();
    notifyListeners();
    return;
  }

  writeStored(ACTIVE_STORE_USER_STORAGE_KEY, normalized);
  if (lastKnownUser === null || lastKnownUser === normalized) {
    void getAccessibleStores();
    return;
  }

  const storeOfOtherUser = getActiveStoreId();
  forgetLoadedStores();
  writeStoredStoreId(undefined);
  void getAccessibleStores(true).then((state) => {
    // What was loaded so far, such as the currency, may be of the other user's store
    if (currentUserUnique === normalized && state.activeStoreId !== storeOfOtherUser) {
      return refreshAndAnnounceStore().finally(announceSwitchFinished);
    }
    return state;
  });
}

function forgetLoadedStores(): void {
  requestGeneration++;
  cachedResponse = null;
  loadingPromise = null;
  activeStoreId = undefined;
}

export function subscribeActiveStore(listener: ActiveStoreListener): () => void {
  listeners.add(listener);
  if (cachedResponse !== null) {
    listener(buildState());
  }
  return () => {
    listeners.delete(listener);
  };
}

export function resetActiveStoreCache(): void {
  requestGeneration++;
  cachedResponse = null;
  activeStoreId = undefined;
  loadingPromise = null;
  currentUserUnique = null;
  writeStoredStoreId(undefined);
  writeStored(ACTIVE_STORE_USER_STORAGE_KEY, undefined);
  listeners.clear();
}
