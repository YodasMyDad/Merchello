export interface LocalizationManagerLike {
  documentLanguage?: string;
  documentDirection?: "ltr" | "rtl";
  localizations?: ReadonlyMap<string, object>;
  fallback?: object;
}

interface LocalizeCapableHost {
  localize?: {
    termOrDefault?: (
      key: string,
      defaultValue: string | null,
      ...args: unknown[]
    ) => string | null;
    string?: (text: string | undefined, ...args: unknown[]) => string;
    lang?: () => string;
    dir?: () => string;
  };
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

let activeLocalizationManager: LocalizationManagerLike | undefined;

/**
 * Connects Umbraco's `umbLocalizationManager` singleton at Backoffice entrypoint startup
 * (without pulling `@umbraco-cms/backoffice/*` custom element side effects into pure utilities/tests).
 */
export function setLocalizationManager(manager: LocalizationManagerLike | undefined): void {
  activeLocalizationManager = manager;
}

function interpolatePlaceholders(template: string, args: unknown[]): string {
  if (args.length === 0) {
    return template;
  }

  return template.replace(/(%(\d+)%|\{(\d+)\})/g, (match, _p1, p2, p3): string => {
    const index = Number(p2 ?? p3);
    return typeof args[index] !== "undefined" ? String(args[index]) : match;
  });
}

/**
 * Looks up a localization term via Umbraco's reactive `UmbLocalizationController` on `host`,
 * falling back cleanly to `fallback` (with `%0%` / `{0}` placeholder interpolation) when a
 * dictionary chunk is not loaded or in stripped unit-test element mocks.
 */
export function localizeTerm(
  host: object | undefined,
  key: string,
  fallback: string,
  ...args: unknown[]
): string {
  const localize = (host as LocalizeCapableHost | undefined)?.localize;
  if (localize?.termOrDefault) {
    const resolved = localize.termOrDefault(key, null, ...args);
    if (resolved !== null) {
      return resolved;
    }
  }

  const staticResolved = lookupLocalizedTerm(key, ...args);
  if (staticResolved !== null) {
    return staticResolved;
  }

  return interpolatePlaceholders(fallback, args);
}

/**
 * Resolves `#section_key` tokens inside a string using Umbraco's `UmbLocalizationController`.
 */
export function localizeString(
  host: object | undefined,
  text: string | undefined,
  ...args: unknown[]
): string {
  if (!text) return "";
  const localize = (host as LocalizeCapableHost | undefined)?.localize;
  if (localize?.string) {
    return localize.string(text, ...args);
  }
  return text.replace(/#\w+/g, (match) => {
    const resolved = lookupLocalizedTerm(match.slice(1), ...args);
    return resolved ?? match;
  });
}

/**
 * Returns the active Umbraco Backoffice formatting locale (e.g. `en-gb`, `en-us`, `da-dk`, `nl-nl`).
 * Safely falls back to `<html lang>`, `navigator.language`, or `undefined` when outside the Backoffice shell.
 */
export function getActiveBackofficeLocale(host?: object): string | undefined {
  const hostLang = (host as LocalizeCapableHost | undefined)?.localize?.lang?.();
  if (hostLang && hostLang.trim().length > 0) {
    return hostLang;
  }

  const managerLang = activeLocalizationManager?.documentLanguage;
  if (managerLang && managerLang.trim().length > 0) {
    return managerLang;
  }

  if (typeof document !== "undefined" && document.documentElement?.lang) {
    return document.documentElement.lang;
  }

  if (typeof navigator !== "undefined" && navigator.language) {
    return navigator.language;
  }

  return undefined;
}

/**
 * Returns whether the given BCP-47 culture tag uses a right-to-left script (e.g. Arabic `ar`, Hebrew `he`).
 */
export function isRtlLanguage(culture?: string | null): boolean {
  const normalized = culture?.trim().toLowerCase();
  if (!normalized) return false;
  const base = normalized.split(/[-_]/)[0];
  return RTL_LANGUAGE_CODES.has(base);
}

/**
 * Returns the active Umbraco Backoffice text direction (`ltr` or `rtl`), mirroring Umbraco's
 * `this.localize.dir()` / `umbLocalizationManager.documentDirection` / `<html dir>`.
 */
export function getActiveBackofficeDirection(host?: object): "ltr" | "rtl" {
  const hostDir = (host as LocalizeCapableHost | undefined)?.localize?.dir?.()?.trim().toLowerCase();
  if (hostDir === "rtl" || hostDir === "ltr") {
    return hostDir;
  }

  const managerDir = activeLocalizationManager?.documentDirection?.trim().toLowerCase();
  if (managerDir === "rtl" || managerDir === "ltr") {
    return managerDir;
  }

  if (typeof document !== "undefined") {
    const docDir = document.documentElement?.dir?.trim().toLowerCase();
    if (docDir === "rtl" || docDir === "ltr") {
      return docDir;
    }
  }

  return "ltr";
}

/**
 * Non-reactive lookup directly against Umbraco's localization manager for pure utility helpers
 * (such as `formatting.ts`) that do not have a LitElement host.
 * Follows Umbraco's lookup order: regional (`da-dk`) → language (`da`) → fallback (`en`).
 */
export function lookupLocalizedTerm(key: string, ...args: unknown[]): string | null {
  const localizations = activeLocalizationManager?.localizations;
  if (!localizations || localizations.size === 0) {
    return null;
  }

  const activeLocale = getActiveBackofficeLocale() ?? "en";
  let language = activeLocale.toLowerCase();
  let regional = language;
  try {
    const parsed = new Intl.Locale(activeLocale);
    language = parsed.language.toLowerCase();
    regional = parsed.region ? `${language}-${parsed.region.toLowerCase()}` : language;
  } catch {
    const parts = activeLocale.toLowerCase().split("-");
    language = parts[0] || "en";
    regional = parts.length > 1 ? `${language}-${parts[1]}` : language;
  }

  const primary = localizations.get(regional) as Record<string, unknown> | undefined;
  const secondary = localizations.get(language) as Record<string, unknown> | undefined;
  const fallback = (activeLocalizationManager?.fallback ?? localizations.get("en")) as
    | Record<string, unknown>
    | undefined;

  const entry = primary?.[key] ?? secondary?.[key] ?? fallback?.[key];
  if (entry === undefined || entry === null) {
    return null;
  }

  if (typeof entry === "function") {
    return String((entry as (...a: unknown[]) => string)(...args));
  }

  return interpolatePlaceholders(String(entry), args);
}

const KNOWN_STATUS_KEYS: Record<string, string> = {
  // Payment statuses
  paid: "merchelloStatus_paid",
  unpaid: "merchelloStatus_unpaid",
  "partially paid": "merchelloStatus_partiallyPaid",
  "partially-paid": "merchelloStatus_partiallyPaid",
  partial: "merchelloStatus_partiallyPaid",
  "awaiting payment": "merchelloStatus_awaitingPayment",
  "awaiting-payment": "merchelloStatus_awaitingPayment",
  refunded: "merchelloStatus_refunded",
  "partially refunded": "merchelloStatus_partiallyRefunded",
  "partially-refunded": "merchelloStatus_partiallyRefunded",
  "charged back": "merchelloStatus_chargedBack",
  "charged-back": "merchelloStatus_chargedBack",
  "payment failed": "merchelloStatus_paymentFailed",
  failed: "merchelloStatus_failed",
  authorized: "merchelloStatus_authorised",
  authorised: "merchelloStatus_authorised",
  captured: "merchelloStatus_captured",
  voided: "merchelloStatus_voided",
  overdue: "merchelloStatus_overdue",
  // Fulfilment & Order statuses
  pending: "merchelloStatus_pending",
  "ready to fulfil": "merchelloStatus_readyToFulfil",
  "ready to fulfill": "merchelloStatus_readyToFulfil",
  processing: "merchelloStatus_processing",
  preparing: "merchelloStatus_preparing",
  fulfilled: "merchelloStatus_fulfilled",
  "partially fulfilled": "merchelloStatus_partiallyFulfilled",
  "partially-fulfilled": "merchelloStatus_partiallyFulfilled",
  unfulfilled: "merchelloStatus_unfulfilled",
  shipped: "merchelloStatus_shipped",
  "in transit": "merchelloStatus_inTransit",
  delivered: "merchelloStatus_delivered",
  "ready for pickup": "merchelloStatus_readyForPickup",
  "ready-for-pickup": "merchelloStatus_readyForPickup",
  "picked up": "merchelloStatus_pickedUp",
  "picked-up": "merchelloStatus_pickedUp",
  completed: "merchelloStatus_completed",
  complete: "merchelloStatus_completed",
  "on hold": "merchelloStatus_onHold",
  "awaiting stock": "merchelloStatus_awaitingStock",
  "awaiting-stock": "merchelloStatus_awaitingStock",
  awaiting: "merchelloStatus_awaitingStock",
  cancelled: "merchelloStatus_cancelled",
  canceled: "merchelloStatus_cancelled",
  // Entity / lifecycle statuses
  active: "merchelloStatus_active",
  inactive: "merchelloStatus_inactive",
  enabled: "merchelloStatus_enabled",
  disabled: "merchelloStatus_disabled",
  draft: "merchelloStatus_draft",
  scheduled: "merchelloStatus_scheduled",
  published: "merchelloStatus_published",
  archived: "merchelloStatus_archived",
  expired: "merchelloStatus_expired",
  paused: "merchelloStatus_paused",
  suspended: "merchelloStatus_suspended",
  depleted: "merchelloStatus_depleted",
  sent: "merchelloStatus_sent",
  abandoned: "merchelloStatus_abandoned",
  recovered: "merchelloStatus_recovered",
  converted: "merchelloStatus_converted",
  running: "merchelloStatus_running",
  queued: "merchelloStatus_queued",
  succeeded: "merchelloStatus_succeeded",
  success: "merchelloStatus_success",
  warning: "merchelloStatus_warning",
  error: "merchelloStatus_error",
  healthy: "merchelloStatus_healthy",
  "in stock": "merchelloStatus_inStock",
  "low stock": "merchelloStatus_lowStock",
  "out of stock": "merchelloStatus_outOfStock",
  "backorder open": "merchelloStatus_backorderOpen",
  "backorder-open": "merchelloStatus_backorderOpen",
  backordered: "merchelloStatus_backordered",
  untracked: "merchelloStatus_untracked",
  "past due": "merchelloStatus_pastDue",
  trialing: "merchelloStatus_trialing",
  // Return (RMA) statuses
  requested: "merchelloStatus_requested",
  approved: "merchelloStatus_approved",
  rejected: "merchelloStatus_rejected",
  received: "merchelloStatus_received",
  // Draft order & customer badge statuses
  "link sent": "merchelloStatus_linkSent",
  "link-sent": "merchelloStatus_linkSent",
  open: "merchelloStatus_open",
  flagged: "merchelloStatus_flagged",
  account: "merchelloStatus_account",
  "tax exempt": "merchelloStatus_taxExempt",
  "tax-exempt": "merchelloStatus_taxExempt",
};

const GENERIC_STATUS_CSS_CLASSES = new Set([
  "warning",
  "danger",
  "info",
  "default",
  "positive",
  "secondary",
  "error",
  "success",
]);

/**
 * Translates known built-in backend status labels (payment, fulfilment, order, discount,
 * subscription, gift card, health check, etc.) while preserving custom merchant statuses untouched.
 */
export function localizeStatusLabel(
  host: object | undefined,
  label: string | undefined,
  cssClass?: string,
): string {
  const trimmed = (label ?? "").trim();
  if (!trimmed) return "";

  const normalizedLabel = trimmed.toLowerCase();
  const normalizedCss = cssClass?.trim().toLowerCase() ?? "";
  const key =
    KNOWN_STATUS_KEYS[normalizedLabel] ??
    (normalizedCss && !GENERIC_STATUS_CSS_CLASSES.has(normalizedCss)
      ? KNOWN_STATUS_KEYS[normalizedCss]
      : undefined);
  if (!key) {
    return trimmed;
  }

  return localizeTerm(host, key, trimmed);
}
