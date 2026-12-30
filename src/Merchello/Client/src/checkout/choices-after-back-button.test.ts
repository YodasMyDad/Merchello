import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";

const folder = resolve(process.cwd(), "src/checkout/components");
const sources = readdirSync(folder)
  .filter((file) => file.endsWith(".ts") && !file.endsWith(".test.ts"))
  .map((file) => ({ file, source: readFileSync(resolve(folder, file), "utf8") }));

/** Every radio button and checkbox in the templates of the checkout, with the file it is in. */
const choices = sources.flatMap(({ file, source }) =>
  [...source.matchAll(/<input\b[^<]*?type="(?:radio|checkbox)"[^<]*?\/>/g)].map(([tag]) => ({ file, tag })),
);

describe("radio buttons and checkboxes of the checkout after the browser's Back button", () => {
  it("finds them", () => {
    // "[type=" is a selector, not a control.
    const written = sources.reduce((count, { source }) => count + (source.match(/(?<!\[)type="(?:radio|checkbox)"/g)?.length ?? 0), 0);

    expect(choices.length).toBeGreaterThan(10);
    expect(choices.length).toBe(written);
  });

  // Chromium puts the old choice back without an event. A shopper who came back from a payment page then saw a payment
  // method or accepted terms that the checkout did not have, and a click on the shown method did nothing.
  it.each(choices)("lets the checkout decide what is chosen: $file", ({ tag }) => {
    expect(tag).toContain('autocomplete="off"');
  });
});
