import { readdirSync, readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { describe, expect, it } from "vitest";

const SRC = resolve(__dirname, "../..");
const sources = readdirSync(SRC, { recursive: true, encoding: "utf8" })
  .filter((file) => file.endsWith(".ts") && !file.endsWith(".test.ts"))
  .map((file) => readFileSync(join(SRC, file), "utf8"));

describe("detail pages inside a workspace with views", () => {
  // Umbraco's workspace editor shows its own content only when no view is registered for that workspace.
  it("do not put their form in a workspace editor that shows the registered view instead", () => {
    const wrappers = sources
      .filter((source) => {
        const content = /<umb-workspace-editor\b[\s\S]*?[^=]>([\s\S]*?)<\/umb-workspace-editor>/.exec(source)?.[1].trim();
        return content && !content.includes('slot="header"');
      })
      .map((source) => /@customElement\("([^"]+)"\)/.exec(source)?.[1]);

    expect(wrappers).toEqual(["merchello-simple-shipping-workspace"]);
    const viewsOfSimpleShipping = sources.filter(
      (source) => source.includes('type: "workspaceView"') && source.includes('match: "Merchello.SimpleShipping.Workspace"'),
    );
    expect(viewsOfSimpleShipping).toEqual([]);
  });
});
