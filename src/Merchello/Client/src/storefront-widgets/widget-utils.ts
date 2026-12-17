let widgetInstanceCounter = 0;

export function createWidgetInstanceId(prefix: string): string {
  widgetInstanceCounter += 1;
  return `${prefix}-${widgetInstanceCounter}`;
}

export function defineCustomElement(tagName: string, ctor: CustomElementConstructor): void {
  if (typeof customElements !== "undefined" && !customElements.get(tagName)) {
    customElements.define(tagName, ctor);
  }
}

export const booleanAttrConverter = {
  fromAttribute(value: string | null): boolean {
    if (value === null) return false;
    const normalized = value.trim().toLowerCase();
    return normalized !== "false" && normalized !== "0";
  },
  toAttribute(value: boolean): string | null {
    return value ? "" : null;
  },
};

export const MERCHELLO_EVENTS = {
  CART_UPDATED: "merchello:cart-updated",
  OPEN_CART: "merchello:open-cart",
  COUNTRY_CHANGED: "merchello:country-changed",
  CURRENCY_CHANGED: "merchello:currency-changed",
  SIGNED_OUT: "merchello:signed-out",
  VAULT_SETUP_READY: "merchello:vault-setup-ready",
} as const;

export interface MerchelloStoreWindowConfig {
  storeId?: string | null;
  storeKey?: string | null;
  pathPrefix?: string | null;
  homeUrl?: string | null;
  basketUrl?: string | null;
  checkoutUrl?: string | null;
  culture?: string | null;
  direction?: "ltr" | "rtl" | null;
  strings?: Record<string, string> | null;
}

const RTL_LANGUAGE_CODES = new Set([
  "ar",
  "arc",
  "dv",
  "fa",
  "ha",
  "he",
  "iw",
  "khw",
  "ks",
  "ku",
  "ps",
  "sd",
  "ug",
  "ur",
  "yi",
]);

export interface WidgetLocalizationResult {
  culture: string;
  direction: "ltr" | "rtl";
  strings: Record<string, string>;
}

let cachedFetchRef: typeof fetch | null = null;
const localizationCache = new Map<string, Promise<WidgetLocalizationResult | null>>();

export function isRtlCulture(culture?: string | null): boolean {
  const normalized = culture?.trim().toLowerCase();
  if (!normalized) return false;
  const base = normalized.split(/[-_]/)[0];
  return RTL_LANGUAGE_CODES.has(base);
}

export function resolveWidgetCulture(explicit?: string | null): string {
  const trimmedExplicit = explicit?.trim();
  if (trimmedExplicit) return trimmedExplicit;

  const fromWindow = getWindowStoreConfig()?.culture?.trim();
  if (fromWindow) return fromWindow;

  if (typeof document !== "undefined") {
    const docLang = document.documentElement?.lang?.trim();
    if (docLang) return docLang;
  }

  return "";
}

export function resolveWidgetDirection(
  culture?: string | null,
  explicitDirection?: string | null,
): "ltr" | "rtl" {
  const normalizedDir = explicitDirection?.trim().toLowerCase();
  if (normalizedDir === "rtl" || normalizedDir === "ltr") {
    return normalizedDir;
  }

  const resolvedCulture = resolveWidgetCulture(culture);
  if (resolvedCulture) {
    return isRtlCulture(resolvedCulture) ? "rtl" : "ltr";
  }

  const windowDir = getWindowStoreConfig()?.direction?.trim().toLowerCase();
  if (windowDir === "rtl" || windowDir === "ltr") {
    return windowDir;
  }

  if (typeof document !== "undefined") {
    const docDir = document.documentElement?.dir?.trim().toLowerCase();
    if (docDir === "rtl" || docDir === "ltr") {
      return docDir;
    }
  }

  return "ltr";
}

export function formatWidgetString(
  strings: Record<string, string>,
  key: string,
  fallback: string,
  ...args: Array<string | number>
): string {
  const raw = strings[key];
  let result = typeof raw === "string" && raw.trim().length > 0 ? raw : fallback;
  for (let i = 0; i < args.length; i++) {
    result = result.split(`{${i}}`).join(String(args[i]));
  }
  return result;
}

export function shouldFetchWidgetLocalization(explicitCulture?: string | null): boolean {
  if (explicitCulture?.trim()) return true;
  const windowConfig = getWindowStoreConfig();
  if (windowConfig?.strings && typeof windowConfig.strings === "object" && !Array.isArray(windowConfig.strings)) {
    return true;
  }
  if (windowConfig?.culture?.trim()) {
    return true;
  }
  if (typeof document !== "undefined" && document.documentElement?.lang?.trim()) {
    return true;
  }
  return false;
}

export function resolveStorefrontLocalizationBase(apiBase: string): string {
  const base = apiBase.replace(/\/+$/, "");
  if (/\/storefront\/catalog$/i.test(base)) {
    return base.replace(/\/catalog$/i, "");
  }
  if (/\/storefront\/reviews$/i.test(base)) {
    return base.replace(/\/reviews$/i, "");
  }
  if (/\/account$/i.test(base)) {
    return base.replace(/\/account$/i, "/storefront");
  }
  if (/\/checkout(?:\/.*)?$/i.test(base)) {
    return base.replace(/\/checkout(?:\/.*)?$/i, "/storefront");
  }
  if (/\/storefront$/i.test(base)) {
    return base;
  }
  return "/api/merchello/storefront";
}

export async function fetchWidgetLocalization(
  apiBase: string,
  explicitCulture: string | null | undefined,
  storeKey: string | null,
  credentials: RequestCredentials,
): Promise<WidgetLocalizationResult | null> {
  const targetCulture = resolveWidgetCulture(explicitCulture);
  const windowConfig = getWindowStoreConfig();
  if (
    windowConfig?.strings &&
    typeof windowConfig.strings === "object" &&
    !Array.isArray(windowConfig.strings) &&
    (!explicitCulture?.trim() ||
      explicitCulture.trim().toLowerCase() === windowConfig.culture?.trim().toLowerCase())
  ) {
    return {
      culture: targetCulture || windowConfig.culture || "en",
      direction: resolveWidgetDirection(targetCulture, windowConfig.direction),
      strings: windowConfig.strings,
    };
  }

  if (cachedFetchRef !== globalThis.fetch) {
    cachedFetchRef = globalThis.fetch;
    localizationCache.clear();
  }

  const storefrontBase = resolveStorefrontLocalizationBase(apiBase);
  const query = targetCulture ? `?culture=${encodeURIComponent(targetCulture)}` : "";
  const url = `${storefrontBase}/localization${query}`;
  const cacheKey = `${url}::${storeKey ?? ""}::${credentials}`;

  const existing = localizationCache.get(cacheKey);
  if (existing) {
    return existing;
  }

  const task = (async (): Promise<WidgetLocalizationResult | null> => {
    try {
      const res = await fetch(url, buildRequestInit(storeKey, credentials));
      if (!res.ok) {
        localizationCache.delete(cacheKey);
        return null;
      }
      const data = (await res.json().catch(() => null)) as {
        culture?: unknown;
        direction?: unknown;
        isRtl?: unknown;
        strings?: unknown;
      } | null;
      if (
        !data ||
        typeof data !== "object" ||
        !data.strings ||
        typeof data.strings !== "object" ||
        Array.isArray(data.strings)
      ) {
        localizationCache.delete(cacheKey);
        return null;
      }
      const resolvedCulture = typeof data.culture === "string" && data.culture.trim() ? data.culture.trim() : targetCulture;
      const explicitDir =
        typeof data.direction === "string"
          ? data.direction
          : data.isRtl === true
            ? "rtl"
            : data.isRtl === false
              ? "ltr"
              : undefined;
      return {
        culture: resolvedCulture || "en",
        direction: resolveWidgetDirection(resolvedCulture, explicitDir),
        strings: data.strings as Record<string, string>,
      };
    } catch {
      localizationCache.delete(cacheKey);
      return null;
    }
  })();

  localizationCache.set(cacheKey, task);
  return task;
}

interface MerchelloWindow extends Window {
  merchelloStore?: MerchelloStoreWindowConfig;
}

const GUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SAFE_COLOR_REGEX =
  /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;
const ALLOWED_BORDER_STYLES = new Set(["none", "solid", "dashed", "dotted", "double"]);

export function getWindowStoreConfig(): MerchelloStoreWindowConfig | undefined {
  return (window as MerchelloWindow).merchelloStore;
}

export function resolveStoreKey(explicit?: string | null): string | null {
  const trimmedExplicit = explicit?.trim();
  if (trimmedExplicit) return trimmedExplicit;

  const fromWindow = getWindowStoreConfig()?.storeKey?.trim();
  if (fromWindow) return fromWindow;

  const fromMeta = document.querySelector<HTMLMetaElement>('meta[name="merchello-store"]')?.content?.trim();
  if (fromMeta) return fromMeta;

  const fromQuery = new URLSearchParams(window.location.search).get("storeId")?.trim();
  return fromQuery || null;
}

export function normalizePathPrefix(pathPrefix?: string | null): string {
  if (!pathPrefix || pathPrefix.includes("\\")) return "";
  const trimmed = pathPrefix.trim().replace(/^\/+|\/+$/g, "");
  return trimmed ? `/${trimmed}` : "";
}

export function resolveStorePathPrefix(explicit?: string | null): string {
  const explicitNormalized = normalizePathPrefix(explicit);
  if (explicitNormalized) return explicitNormalized;
  return normalizePathPrefix(getWindowStoreConfig()?.pathPrefix);
}

export function resolveCheckoutUrl(explicit?: string | null): string {
  const trimmedExplicit = explicit?.trim();
  if (trimmedExplicit) return resolveSafeUrl(trimmedExplicit) ?? "/checkout";

  const fromWindow = getWindowStoreConfig()?.checkoutUrl?.trim();
  if (fromWindow) return resolveSafeUrl(fromWindow) ?? "/checkout";

  const prefix = resolveStorePathPrefix();
  return prefix ? `${prefix}/checkout` : "/checkout";
}

export function resolveBasketUrl(explicit?: string | null): string | null {
  const trimmedExplicit = explicit?.trim();
  if (trimmedExplicit) return resolveSafeUrl(trimmedExplicit);

  const fromWindow = getWindowStoreConfig()?.basketUrl?.trim();
  if (fromWindow) return resolveSafeUrl(fromWindow);

  return null;
}

export function buildStorefrontHeaders(
  storeKey: string | null,
  extra?: Record<string, string>,
): Record<string, string> | undefined {
  if (!storeKey && !extra) return undefined;
  const headers: Record<string, string> = { ...(extra ?? {}) };
  if (storeKey) {
    headers["X-Merchello-Store"] = storeKey;
  }
  return headers;
}

export function buildRequestInit(
  storeKey: string | null,
  credentials: RequestCredentials,
  init: RequestInit = {},
): RequestInit {
  const requestInit: RequestInit = {
    credentials,
    ...init,
  };

  const method = (init.method ?? "GET").toUpperCase();
  const isMutating = method !== "GET" && method !== "HEAD" && method !== "OPTIONS";

  if (!storeKey && !isMutating) {
    return requestInit;
  }

  const headers: Record<string, string> = {};
  if (init.headers instanceof Headers) {
    init.headers.forEach((value, key) => {
      headers[key] = value;
    });
  } else if (Array.isArray(init.headers)) {
    for (const [key, value] of init.headers) {
      headers[key] = value;
    }
  } else if (init.headers) {
    Object.assign(headers, init.headers as Record<string, string>);
  }

  if (storeKey) {
    headers["X-Merchello-Store"] = storeKey;
  }

  if (isMutating) {
    const hasCsrfHeader = Object.keys(headers).some(
      (key) => key.toLowerCase() === "x-requested-with" || key.toLowerCase() === "x-merchello-csrf",
    );
    if (!hasCsrfHeader) {
      headers["X-Requested-With"] = "fetch";
    }
  }

  requestInit.headers = headers;
  return requestInit;
}

export function resolveSafeExternalUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed || trimmed.includes("\\")) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol === "http:" || parsed.protocol === "https:") {
      return parsed.href;
    }
  } catch {
    // Invalid URL
  }
  return null;
}

export function resolveSafeUrl(url: string | null | undefined, allowRelative = true): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed || trimmed.includes("\\")) return null;

  if (allowRelative && trimmed.startsWith("/") && !trimmed.startsWith("//")) {
    try {
      const baseOrigin =
        typeof window !== "undefined" && window.location?.origin && window.location.origin !== "null"
          ? window.location.origin
          : "https://merchello.local";
      const parsed = new URL(trimmed, baseOrigin);
      if (parsed.origin !== baseOrigin) {
        return null;
      }
    } catch {
      return null;
    }
    return trimmed;
  }

  return resolveSafeExternalUrl(trimmed);
}

export function resolveSafeSameOriginUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed || trimmed.includes("\\") || /[\u0000-\u001F\u007F]/.test(trimmed)) {
    return null;
  }

  const currentOrigin =
    typeof window !== "undefined" && window.location?.origin && window.location.origin !== "null"
      ? window.location.origin
      : null;

  if (trimmed.startsWith("/")) {
    if (trimmed.startsWith("//")) return null;
    const baseOrigin = currentOrigin ?? "https://merchello.local";
    try {
      const parsed = new URL(trimmed, baseOrigin);
      if (parsed.origin !== baseOrigin || parsed.username || parsed.password) {
        return null;
      }
      return trimmed;
    } catch {
      return null;
    }
  }

  if (!currentOrigin) {
    return null;
  }

  try {
    const parsed = new URL(trimmed);
    if (
      (parsed.protocol === "http:" || parsed.protocol === "https:") &&
      parsed.origin === currentOrigin &&
      !parsed.username &&
      !parsed.password
    ) {
      return parsed.href;
    }
  } catch {
    // Invalid URL
  }

  return null;
}

export function resolveSafeImageUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed || GUID_REGEX.test(trimmed)) return null;
  return resolveSafeUrl(trimmed, true);
}

export function resolveProductUrl(
  rootUrl: string | null | undefined,
  explicitPrefix?: string | null,
): string | null {
  if (!rootUrl) return null;
  const trimmed = rootUrl.trim();
  if (!trimmed || trimmed.includes("\\")) return null;

  if (trimmed.startsWith("http://") || trimmed.startsWith("https://")) {
    return resolveSafeExternalUrl(trimmed);
  }

  if (trimmed.startsWith("//") || trimmed.includes(":")) {
    return null;
  }

  const cleanSlug = trimmed.replace(/^\/+/, "");
  if (!cleanSlug) return null;

  const prefix = resolveStorePathPrefix(explicitPrefix);
  const candidate =
    prefix && (cleanSlug === prefix.slice(1) || cleanSlug.startsWith(`${prefix.slice(1)}/`))
      ? `/${cleanSlug}`
      : prefix
        ? `${prefix}/${cleanSlug}`
        : `/${cleanSlug}`;

  return resolveSafeUrl(candidate, true);
}

export function getMonogram(name: string | null | undefined): string {
  const words = (name ?? "").trim().split(/\s+/).filter(Boolean);
  if (words.length === 0) return "M";
  return words
    .slice(0, 2)
    .map((w) => w.charAt(0).toUpperCase())
    .join("");
}

export function dispatchMerchelloEvent<T = Record<string, unknown>>(name: string, detail?: T): void {
  window.dispatchEvent(detail === undefined ? new CustomEvent(name) : new CustomEvent<T>(name, { detail }));
}

const externalScriptPromises = new Map<string, Promise<void>>();

export function loadExternalScript(src: string, isReady?: () => boolean): Promise<void> {
  const safeSrc = resolveSafeExternalUrl(src);
  if (!safeSrc || !safeSrc.startsWith("https://")) {
    return Promise.reject(new Error("Only HTTPS script URLs are supported."));
  }

  if (isReady?.()) {
    return Promise.resolve();
  }

  const cached = externalScriptPromises.get(safeSrc);
  if (cached) {
    return cached;
  }

  if (typeof document === "undefined") {
    return Promise.reject(new Error("Document is unavailable."));
  }

  const existing = Array.from(document.querySelectorAll<HTMLScriptElement>("script[src]")).find(
    (s) => s.src === safeSrc || s.getAttribute("src") === safeSrc,
  );
  if (existing) {
    if (existing.dataset.merchelloLoaded === "true") {
      return Promise.resolve();
    }

    const pendingExisting = new Promise<void>((resolve, reject) => {
      let settled = false;
      const cleanup = () => {
        existing.removeEventListener("load", onLoad);
        existing.removeEventListener("error", onError);
        if (timeoutId !== undefined) {
          globalThis.clearTimeout(timeoutId);
        }
      };
      const onLoad = () => {
        if (settled) return;
        settled = true;
        cleanup();
        existing.dataset.merchelloLoaded = "true";
        delete existing.dataset.merchelloLoading;
        resolve();
      };
      const onError = () => {
        if (settled) return;
        settled = true;
        cleanup();
        externalScriptPromises.delete(safeSrc);
        delete existing.dataset.merchelloLoading;
        reject(new Error(`Failed to load script: ${safeSrc}`));
      };
      const timeoutId = globalThis.setTimeout(() => {
        if (settled) return;
        if (isReady?.()) {
          onLoad();
          return;
        }
        onError();
      }, 15_000);

      existing.addEventListener("load", onLoad, { once: true });
      existing.addEventListener("error", onError, { once: true });
    });

    externalScriptPromises.set(safeSrc, pendingExisting);
    return pendingExisting;
  }

  const promise = new Promise<void>((resolve, reject) => {
    const script = document.createElement("script");
    script.src = safeSrc;
    script.async = true;
    script.dataset.merchelloLoading = "true";
    script.onload = () => {
      script.dataset.merchelloLoaded = "true";
      delete script.dataset.merchelloLoading;
      resolve();
    };
    script.onerror = () => {
      externalScriptPromises.delete(safeSrc);
      script.remove();
      reject(new Error(`Failed to load script: ${safeSrc}`));
    };
    document.head.appendChild(script);
  });

  externalScriptPromises.set(safeSrc, promise);
  return promise;
}

export function formatCurrencyFallback(
  amount: number,
  currencyCode?: string | null,
  locale?: string,
): string {
  const code = currencyCode?.trim() || "USD";
  const resolvedLocale = locale?.trim() || undefined;
  try {
    return new Intl.NumberFormat(resolvedLocale, {
      style: "currency",
      currency: code,
    }).format(amount);
  } catch {
    return `${code} ${amount}`;
  }
}

const OPAQUE_UPLOAD_TOKEN_REGEX = /^[0-9a-f]{32}\.([a-z0-9]{1,10})$/i;

export function formatCustomPropertyKey(key: string | null | undefined): string {
  const raw = (key ?? "").trim();
  if (!raw) {
    return "";
  }

  // Keep already human-formatted labels containing spaces intact
  if (/\s/.test(raw) && !raw.includes("_") && !raw.includes("-")) {
    return raw;
  }

  const spaced = raw
    .replace(/[_-]+/g, " ")
    .replace(/([a-z])([A-Z])/g, "$1 $2")
    .replace(/([A-Za-z])(\d)/g, "$1 $2")
    .replace(/(\d)([A-Za-z])/g, "$1 $2")
    .replace(/\s+/g, " ")
    .trim();

  return spaced
    .split(" ")
    .map((word) => (word.length > 0 ? word.charAt(0).toUpperCase() + word.slice(1) : ""))
    .join(" ");
}

export function formatCustomPropertyValue(
  value: string | null | undefined,
  fallbackLabel = "Uploaded file",
): string {
  const raw = (value ?? "").trim();
  if (!raw) {
    return "";
  }

  const uploadPrefix = "merchello-upload:";
  if (raw.toLowerCase().startsWith(uploadPrefix)) {
    const rest = raw.slice(uploadPrefix.length);
    const colonIdx = rest.indexOf(":");
    const candidate = colonIdx >= 0 ? rest.slice(colonIdx + 1) : rest;
    const filename = candidate.split(/[\\/]/).pop()?.trim();
    return filename || fallbackLabel;
  }

  const opaqueMatch = OPAQUE_UPLOAD_TOKEN_REGEX.exec(raw);
  if (opaqueMatch) {
    const ext = opaqueMatch[1]?.toUpperCase();
    return ext ? `${fallbackLabel} (${ext})` : fallbackLabel;
  }

  return raw;
}

export interface UpsellElementStyle {
  textColor?: string | null;
  backgroundColor?: string | null;
  borderColor?: string | null;
  borderStyle?: string | null;
  borderWidth?: number | null;
  borderRadius?: number | null;
}

export interface UpsellSurfaceStyle {
  container?: UpsellElementStyle | null;
  heading?: UpsellElementStyle | null;
  message?: UpsellElementStyle | null;
  productCard?: UpsellElementStyle | null;
  productName?: UpsellElementStyle | null;
  productPrice?: UpsellElementStyle | null;
  [key: string]: UpsellElementStyle | null | undefined;
}

export function buildSanitizedUpsellStyle(
  surfaceStyle: UpsellSurfaceStyle | null | undefined,
  elementKey: string,
): string {
  const elStyle = surfaceStyle?.[elementKey];
  if (!elStyle || typeof elStyle !== "object") return "";

  const parts: string[] = [];
  if (typeof elStyle.textColor === "string" && SAFE_COLOR_REGEX.test(elStyle.textColor.trim())) {
    parts.push(`color: ${elStyle.textColor.trim()}`);
  }
  if (typeof elStyle.backgroundColor === "string" && SAFE_COLOR_REGEX.test(elStyle.backgroundColor.trim())) {
    parts.push(`background-color: ${elStyle.backgroundColor.trim()}`);
  }
  if (typeof elStyle.borderColor === "string" && SAFE_COLOR_REGEX.test(elStyle.borderColor.trim())) {
    parts.push(`border-color: ${elStyle.borderColor.trim()}`);
  }
  if (typeof elStyle.borderStyle === "string" && ALLOWED_BORDER_STYLES.has(elStyle.borderStyle.trim().toLowerCase())) {
    parts.push(`border-style: ${elStyle.borderStyle.trim().toLowerCase()}`);
  } else if (elStyle.borderColor || (elStyle.borderWidth != null && Number.isFinite(Number(elStyle.borderWidth)))) {
    parts.push("border-style: solid");
  }
  if (elStyle.borderWidth != null && Number.isFinite(Number(elStyle.borderWidth))) {
    const width = Math.min(12, Math.max(0, Math.round(Number(elStyle.borderWidth))));
    parts.push(`border-width: ${width}px`);
  }
  if (elStyle.borderRadius != null && Number.isFinite(Number(elStyle.borderRadius))) {
    const radius = Math.min(64, Math.max(0, Math.round(Number(elStyle.borderRadius))));
    parts.push(`border-radius: ${radius}px`);
  }
  return parts.join("; ");
}
