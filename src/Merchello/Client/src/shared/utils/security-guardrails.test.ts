import { readdirSync, readFileSync, statSync } from "node:fs";
import { join, relative } from "node:path";
import { describe, expect, it } from "vitest";

const CLIENT_SRC_ROOT = join(__dirname, "..", "..");

function collectTsFiles(dir: string): string[] {
  const results: string[] = [];
  for (const entry of readdirSync(dir)) {
    const full = join(dir, entry);
    const st = statSync(full);
    if (st.isDirectory()) {
      results.push(...collectTsFiles(full));
    } else if (entry.endsWith(".ts") && !entry.endsWith(".test.ts") && !entry.endsWith(".d.ts")) {
      results.push(full);
    }
  }
  return results;
}

describe("Frontend security & routing static guardrails (S13-01, S13-02, B39b)", () => {
  const sourceFiles = collectTsFiles(CLIENT_SRC_ROOT);

  it("never mutates DOMPurify.sanitize(...) output via .replace(...) before rendering (S13-01)", () => {
    const violations: string[] = [];

    for (const file of sourceFiles) {
      const content = readFileSync(file, "utf8");
      if (!content.includes("DOMPurify.sanitize")) {
        continue;
      }

      // 1. Direct chaining: DOMPurify.sanitize(...).replace(
      if (/DOMPurify\.sanitize\([\s\S]*?\)\s*\.replace\s*\(/m.test(content)) {
        violations.push(`${relative(CLIENT_SRC_ROOT, file)}: chained .replace() on DOMPurify.sanitize(...)`);
      }

      // 2. Variable assigned from DOMPurify.sanitize(...) and subsequently mutated via .replace(
      const assignedVars = [...content.matchAll(/(?:const|let)\s+(\w+)\s*=\s*DOMPurify\.sanitize\s*\(/g)].map(
        (m) => m[1]
      );
      for (const varName of assignedVars) {
        const replacePattern = new RegExp(`\\b${varName}\\s*\\.replace\\s*\\(`);
        if (replacePattern.test(content)) {
          violations.push(`${relative(CLIENT_SRC_ROOT, file)}: post-sanitize '${varName}.replace(...)' mutation`);
        }
      }
    }

    expect(violations).toEqual([]);
  }, 30_000);

  it("sets data-router-slot='disabled' on every blob download anchor element (S13-02)", () => {
    const violations: string[] = [];

    for (const file of sourceFiles) {
      const content = readFileSync(file, "utf8");
      if (!/createElement\(\s*["']a["']\s*\)/.test(content)) {
        continue;
      }

      if (!/\.download\s*=/.test(content)) {
        continue;
      }

      const hasDisabledSlot =
        content.includes('setAttribute("data-router-slot", "disabled")') ||
        content.includes("setAttribute('data-router-slot', 'disabled')") ||
        content.includes('dataset.routerSlot = "disabled"') ||
        content.includes("dataset.routerSlot = 'disabled'");

      if (!hasDisabledSlot) {
        violations.push(
          `${relative(CLIENT_SRC_ROOT, file)}: creates <a download> without data-router-slot="disabled"`
        );
      }
    }

    expect(violations).toEqual([]);
  }, 30_000);
});
