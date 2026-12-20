/**
 * Backend ProviderSettingsMaskingHelper returns this literal mask for persisted secrets
 * and preserves the stored secret when blank or masked is submitted back on update.
 */
export const MASKED_PROVIDER_SECRET = "********";

const CONNECTION_TARGET_KEYS = new Set([
  "shopdomain",
  "apibaseurl",
  "baseurl",
  "endpoint",
  "host",
]);

const CONNECTION_TARGET_KEY_SUFFIXES = [
  "url",
  "uri",
  "host",
  "hostname",
  "domain",
  "endpoint",
  "server",
  "baseaddress",
];

export interface ProviderSecretFieldLike {
  key: string;
  fieldType?: string | null;
  isSensitive?: boolean;
}

export interface ProviderScopeLike {
  inheritsGlobal?: boolean;
  isStoreOverride?: boolean;
}

export function isMaskedProviderSecret(value: string | null | undefined): boolean {
  return value === MASKED_PROVIDER_SECRET;
}

export function isCreatingProviderStoreOverride(
  scope: ProviderScopeLike | null | undefined,
): boolean {
  return Boolean(scope?.inheritsGlobal && !scope?.isStoreOverride);
}

function isConnectionTargetField(field: ProviderSecretFieldLike): boolean {
  if (field.fieldType?.toLowerCase() === "url") {
    return true;
  }

  const keyLower = field.key.trim().toLowerCase();
  if (!keyLower) {
    return false;
  }

  return (
    CONNECTION_TARGET_KEYS.has(keyLower) ||
    CONNECTION_TARGET_KEY_SUFFIXES.some((suffix) => keyLower.endsWith(suffix))
  );
}

function normalizeConnectionTargetValue(value: string | null | undefined): string {
  const trimmed = (value ?? "").trim();
  if (!trimmed) {
    return "";
  }

  try {
    const parsed = new URL(trimmed);
    const path = parsed.pathname.replace(/\/+$/, "");
    return `${parsed.protocol.toLowerCase()}//${parsed.host.toLowerCase()}${path}${parsed.search}`;
  } catch {
    const withoutTrailingSlash = trimmed.replace(/\/+$/, "");
    const slashIndex = withoutTrailingSlash.indexOf("/");
    if (slashIndex < 0) {
      return withoutTrailingSlash.toLowerCase();
    }
    return (
      withoutTrailingSlash.slice(0, slashIndex).toLowerCase() +
      withoutTrailingSlash.slice(slashIndex)
    );
  }
}

export function hasProviderConnectionTargetChanged(
  fields: readonly ProviderSecretFieldLike[],
  initialValues: Readonly<Record<string, string>>,
  currentValues: Readonly<Record<string, string>>,
): boolean {
  for (const field of fields) {
    if (!isConnectionTargetField(field)) {
      continue;
    }

    const initialNorm = normalizeConnectionTargetValue(initialValues[field.key]);
    const currentNorm = normalizeConnectionTargetValue(currentValues[field.key]);
    if (initialNorm !== currentNorm) {
      return true;
    }
  }

  return false;
}

export function getSafeProviderScriptUrl(
  url: string | null | undefined,
  options?: { allowAppPluginsRelative?: boolean; currentProtocol?: string },
): string | null {
  if (!url) {
    return null;
  }

  const trimmed = url.trim();
  if (!trimmed || trimmed.startsWith("//")) {
    return null;
  }

  if (
    options?.allowAppPluginsRelative &&
    trimmed.startsWith("/App_Plugins/Merchello/") &&
    !trimmed.includes("..") &&
    !trimmed.includes("\\")
  ) {
    return trimmed;
  }

  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol === "https:") {
      return parsed.href;
    }

    const currentProtocol =
      options?.currentProtocol ??
      (typeof window !== "undefined" ? window.location.protocol : "https:");
    const isLoopback =
      parsed.hostname === "localhost" ||
      parsed.hostname === "127.0.0.1" ||
      parsed.hostname === "[::1]";
    if (parsed.protocol === "http:" && currentProtocol !== "https:" && isLoopback) {
      return parsed.href;
    }

    return null;
  } catch {
    return null;
  }
}
