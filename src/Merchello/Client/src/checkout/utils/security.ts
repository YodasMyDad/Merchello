import DOMPurify from "dompurify";

const ALLOWED_SAME_ORIGIN_PREFIXES = ["/checkout", "/"];
const SAFE_COLOR_PATTERN = /^(#[0-9a-fA-F]{3,8}|rgb\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*\)|rgba\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*(0|1|0?\.\d+)\s*\)|[a-zA-Z]{3,20})$/;

export function escapeHtml(value: string | null | undefined): string {
  if (value === null || value === undefined) {
    return "";
  }
  return String(value).replace(/[&<>"']/g, (char) => {
    switch (char) {
      case "&":
        return "&amp;";
      case "<":
        return "&lt;";
      case ">":
        return "&gt;";
      case '"':
        return "&quot;";
      case "'":
        return "&#39;";
      default:
        return char;
    }
  });
}

export function isValidRedirectUrl(
  url: string | null | undefined,
  options: { allowExternal?: boolean } = {},
): boolean {
  if (!url || typeof url !== "string") {
    return false;
  }

  const trimmed = url.trim();
  if (!trimmed || trimmed.startsWith("//")) {
    return false;
  }

  try {
    const parsed = new URL(trimmed, window.location.origin);
    const isSameOrigin = parsed.origin === window.location.origin;

    if (isSameOrigin) {
      if (parsed.protocol !== "https:" && parsed.protocol !== "http:") {
        return false;
      }
      return ALLOWED_SAME_ORIGIN_PREFIXES.some(
        (prefix) => parsed.pathname === prefix || parsed.pathname.startsWith(prefix),
      );
    }

    if (options.allowExternal === true) {
      return parsed.protocol === "https:";
    }

    return false;
  } catch {
    return false;
  }
}

export function safeRedirect(
  url: string | null | undefined,
  options: { fallback?: string; allowExternal?: boolean } = {},
): void {
  const fallback = options.fallback ?? "/checkout";
  if (url && isValidRedirectUrl(url, { allowExternal: options.allowExternal })) {
    window.location.assign(url);
    return;
  }
  window.location.assign(fallback);
}

export function sanitizeRichHtml(html: string | null | undefined): string {
  if (!html) {
    return "";
  }
  return DOMPurify.sanitize(html, {
    USE_PROFILES: { html: true },
    FORBID_TAGS: ["script", "iframe", "object", "embed", "form", "input", "style"],
    FORBID_ATTR: ["onerror", "onload", "onclick", "onmouseover", "style"],
  });
}

export function sanitizeIconHtml(html: string | null | undefined): string {
  if (!html) {
    return "";
  }
  return DOMPurify.sanitize(html, {
    USE_PROFILES: { svg: true, svgFilters: true, html: true },
    ADD_TAGS: ["svg", "path", "rect", "circle", "ellipse", "polygon", "polyline", "line", "g", "defs", "linearGradient", "stop", "text", "img"],
    ADD_ATTR: ["viewBox", "fill", "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin", "d", "cx", "cy", "r", "rx", "ry", "x", "y", "width", "height", "xmlns", "opacity", "class", "src", "alt", "text-anchor", "font-size", "font-weight"],
    FORBID_TAGS: ["script", "iframe", "object", "embed", "foreignObject"],
    FORBID_ATTR: ["onerror", "onload", "onclick", "onmouseover"],
  });
}

export function sanitizeCssColor(value: string | null | undefined): string | null {
  if (!value || typeof value !== "string") {
    return null;
  }
  const trimmed = value.trim();
  return SAFE_COLOR_PATTERN.test(trimmed) ? trimmed : null;
}

export function createIdempotencyKey(prefix = "chk"): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }
  return `${prefix}-${Date.now()}-${Math.random().toString(16).slice(2)}`;
}
