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
} as const;

export interface MerchelloStoreWindowConfig {
  storeId?: string | null;
  storeKey?: string | null;
  pathPrefix?: string | null;
  homeUrl?: string | null;
  basketUrl?: string | null;
  checkoutUrl?: string | null;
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
  if (storeKey) {
    const headers: Record<string, string> = {
      ...((init.headers as Record<string, string> | undefined) ?? {}),
      "X-Merchello-Store": storeKey,
    };
    requestInit.headers = headers;
  }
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

export function formatCurrencyFallback(amount: number, currencyCode?: string | null): string {
  const code = currencyCode?.trim() || "USD";
  try {
    return new Intl.NumberFormat(undefined, {
      style: "currency",
      currency: code,
    }).format(amount);
  } catch {
    return `${code} ${amount}`;
  }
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
