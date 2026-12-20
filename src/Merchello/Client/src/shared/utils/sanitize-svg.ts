import DOMPurify from "dompurify";

/**
 * Sanitizes plugin-supplied SVG markup before rendering with Lit's unsafeHTML.
 * Strips scripts, event handlers, foreignObject, and unsafe URLs while preserving vector geometry.
 */
export function sanitizeSvg(svg: string | null | undefined): string {
  if (!svg) return "";
  return DOMPurify.sanitize(svg, {
    USE_PROFILES: { svg: true, svgFilters: true },
    FORBID_TAGS: ["script", "foreignObject", "iframe", "object", "embed", "style"],
    FORBID_ATTR: ["onerror", "onload", "onclick", "onmouseover"],
  });
}

/**
 * Sanitizes plugin-supplied icon HTML/SVG markup before rendering with Lit's unsafeHTML.
 */
export function sanitizeIconHtml(markup: string | null | undefined): string {
  if (!markup) return "";
  return DOMPurify.sanitize(markup, {
    USE_PROFILES: { html: true, svg: true, svgFilters: true },
    FORBID_TAGS: ["script", "foreignObject", "iframe", "object", "embed", "style"],
    FORBID_ATTR: ["onerror", "onload", "onclick", "onmouseover"],
  });
}
