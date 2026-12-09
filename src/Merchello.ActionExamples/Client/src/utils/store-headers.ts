const ACTIVE_STORE_STORAGE_KEY = "merchello.activeStoreId";

export function getActiveStoreId(): string | undefined {
  try {
    if (typeof window === "undefined" || !window.sessionStorage) {
      return undefined;
    }
    const raw = window.sessionStorage.getItem(ACTIVE_STORE_STORAGE_KEY);
    return raw && raw.trim() ? raw.trim() : undefined;
  } catch {
    return undefined;
  }
}

export function buildMerchelloApiHeaders(token?: string): Record<string, string> {
  const headers: Record<string, string> = { "Content-Type": "application/json" };
  if (token) {
    headers["Authorization"] = `Bearer ${token}`;
  }
  const activeStoreId = getActiveStoreId();
  if (activeStoreId) {
    headers["X-Merchello-Store"] = activeStoreId;
  }
  return headers;
}
