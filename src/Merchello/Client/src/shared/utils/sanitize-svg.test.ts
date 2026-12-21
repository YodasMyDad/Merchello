import { describe, it, expect } from "vitest";
import { sanitizeIconHtml, sanitizeSvg } from "@shared/utils/sanitize-svg.js";

describe("sanitize-svg", () => {
  it("preserves safe SVG markup", () => {
    const svg = '<svg viewBox="0 0 24 24"><path d="M0 0h24v24H0z" fill="currentColor"></path></svg>';
    const sanitized = sanitizeSvg(svg);
    expect(sanitized).toContain("<svg");
    expect(sanitized).toContain("<path");
    expect(sanitized).toContain('viewBox="0 0 24 24"');
  });

  it("strips script tags and inline event handlers from SVG", () => {
    const malicious =
      '<svg onload="alert(1)"><script>alert(2)</script><path d="M0 0" onclick="evil()"></path></svg>';
    const sanitized = sanitizeSvg(malicious);
    expect(sanitized).not.toContain("<script");
    expect(sanitized).not.toContain("onload");
    expect(sanitized).not.toContain("onclick");
    expect(sanitized).not.toContain("alert(");
  });

  it("strips foreignObject and iframe elements from SVG", () => {
    const malicious = '<svg><foreignObject><iframe src="https://evil.test"></iframe></foreignObject></svg>';
    const sanitized = sanitizeSvg(malicious);
    expect(sanitized).not.toContain("foreignObject");
    expect(sanitized).not.toContain("iframe");
  });

  it("returns empty string for nullish or empty inputs", () => {
    expect(sanitizeSvg(null)).toBe("");
    expect(sanitizeSvg(undefined)).toBe("");
    expect(sanitizeSvg("")).toBe("");
    expect(sanitizeIconHtml(null)).toBe("");
    expect(sanitizeIconHtml(undefined)).toBe("");
  });

  it("strips style tags from SVG to prevent shadow-DOM CSS injection (S13-08)", () => {
    const malicious = '<svg><style>*{display:none !important}</style><path d="M0 0"/></svg>';
    const sanitized = sanitizeSvg(malicious);
    expect(sanitized).toContain("<path");
    expect(sanitized).not.toContain("<style");
    expect(sanitized).not.toContain("display:none");
  });

  it("sanitizes HTML icon snippets while stripping style and scripts", () => {
    const dirty = '<span class="brand"><style>body{display:none}</style><img src="x" onerror="alert(1)" /></span>';
    const sanitized = sanitizeIconHtml(dirty);
    expect(sanitized).toContain("<span");
    expect(sanitized).not.toContain("<style");
    expect(sanitized).not.toContain("onerror");
  });
});
