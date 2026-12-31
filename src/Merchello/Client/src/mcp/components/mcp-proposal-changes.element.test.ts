import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: <T>(base: T): T => base,
}));

import type { McpProposalChangeItemDto } from "@mcp/types/mcp.types.js";
import type { MerchelloMcpLongTextElement } from "@mcp/components/mcp-long-text.element.js";
import { MerchelloMcpProposalChangesElement } from "@mcp/components/mcp-proposal-changes.element.js";

async function render(changes: McpProposalChangeItemDto[]): Promise<ShadowRoot> {
  const element = new MerchelloMcpProposalChangesElement();
  element.changes = changes;
  document.body.appendChild(element);
  await element.updateComplete;
  await Promise.all(longTexts(element.shadowRoot!).map((text) => text.updateComplete));
  return element.shadowRoot!;
}

function longTexts(root: ShadowRoot): MerchelloMcpLongTextElement[] {
  return Array.from(root.querySelectorAll<MerchelloMcpLongTextElement>("merchello-mcp-long-text"));
}

/** The text of an element, with that of the long texts in it. */
function textOf(element: Element | null): string {
  if (!element) return "";
  return Array.from(element.childNodes)
    .map((node) => {
      if (node.nodeType === Node.TEXT_NODE) return node.textContent ?? "";
      if (!(node instanceof Element)) return "";
      return node.matches("merchello-mcp-long-text")
        ? Array.from(node.shadowRoot!.children).filter((e) => e.tagName !== "STYLE").map((e) => e.textContent).join("")
        : textOf(node);
    })
    .join("");
}

function rows(root: ShadowRoot): HTMLElement[] {
  return Array.from(root.querySelectorAll<HTMLElement>('[data-testid="proposal-change"]'));
}

describe("mcp proposal changes", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("shows every change with its old and new value", async () => {
    const root = await render([
      { entity: "Email: Order confirmation", field: "BccExpression", operation: "update", oldValue: null, newValue: "copy@example.com" },
      { entity: "Email: Order confirmation", field: "Subject", operation: "update", oldValue: "Old", newValue: "New" },
    ]);

    expect(rows(root)).toHaveLength(2);
    expect(textOf(rows(root)[0])).toContain("BccExpression");
    expect(textOf(rows(root)[0])).toContain("Not set");
    expect(textOf(rows(root)[0])).toContain("copy@example.com");
    // Not on the cell itself: its own white space would show in front of the value
    expect(textOf(rows(root)[1].querySelector("div.old"))).toBe("Old");
    expect(textOf(rows(root)[1].querySelector(".value")).trim()).toBe("New");
  });

  it("shows a cleared value as a change", async () => {
    const root = await render([
      { entity: "Discount", field: "MinimumSpend", operation: "clear", oldValue: "50", newValue: null },
    ]);

    const row = rows(root)[0];
    expect(row.textContent).toContain("Clear");
    expect(textOf(row.querySelector(".old")).trim()).toBe("50");
    expect(row.querySelector(".value .not-set")).not.toBeNull();
  });

  it("does not render markup from a value", async () => {
    const attack = '<img src=x onerror="alert(1)"><script>alert(1)</script>';
    const root = await render([
      { entity: attack, field: attack, operation: attack, oldValue: attack, newValue: attack, note: attack, alerts: [{ code: attack, detail: attack }] },
    ]);

    expect(root.querySelector("img, script")).toBeNull();
    longTexts(root).forEach((text) => expect(text.shadowRoot!.querySelector("img, script")).toBeNull());
    expect(textOf(root.querySelector(".value")).trim()).toBe(attack);
  });

  it("shortens a long value, says so at the top, and opens it in full", async () => {
    const value = `${"word ".repeat(400)}last words`;
    const root = await render([
      { entity: "Product", field: "Description", operation: "update", oldValue: "x", newValue: value, alerts: [{ code: "longValue", detail: "2010" }] },
      { entity: "Product", field: "Name", operation: "update", oldValue: "a", newValue: "b" },
    ]);

    const count = root.querySelector('[data-testid="proposal-change-count"]');
    expect(count?.textContent).toContain("Changes in this list: 2");
    expect(count?.querySelector(".shortened")?.textContent).toContain("1");
    expect(root.querySelector('[data-alert="longValue"]')?.textContent).toContain("2,010");
    const text = root.querySelector<MerchelloMcpLongTextElement>(".value merchello-mcp-long-text")!;
    expect(textOf(root.querySelector(".value")).length).toBeLessThan(600);
    expect(text.shadowRoot!.textContent).toContain("last words");

    text.shadowRoot!.querySelector<HTMLElement>("uui-button")!.click();
    await text.updateComplete;

    expect(text.shadowRoot!.querySelector("bdi")?.textContent).toBe(value);
  });

  it("names the record on every button, and the button keeps the focus", async () => {
    const long = "word ".repeat(400);
    const root = await render([
      { entity: "Product: Red\u200B mug", field: "Description", operation: "update", oldValue: long, newValue: long },
      { entity: `Product: ${"n".repeat(5000)}`, field: "Name", operation: "update", oldValue: "a", newValue: "b", note: long },
    ]);

    const buttons = longTexts(root).flatMap((text) => Array.from(text.shadowRoot!.querySelectorAll<HTMLElement>("uui-button")));
    const labels = buttons.map((button) => button.getAttribute("label"));
    expect(labels).toEqual([
      "Show all: Before, Description, Product: Red mug",
      "Show all: After, Description, Product: Red mug",
      expect.stringMatching(/^Show all: Entity, Name, Product: n+…$/),
      expect.stringMatching(/^Show all: word word .*…$/),
    ]);
    labels.forEach((label) => expect(label!.length).toBeLessThan(100));

    const text = root.querySelector<MerchelloMcpLongTextElement>(".value merchello-mcp-long-text")!;
    const button = text.shadowRoot!.querySelector<HTMLElement>("uui-button")!;
    button.tabIndex = 0;
    button.focus();
    for (const action of ["Show less", "Show all"]) {
      button.click();
      await text.updateComplete;
      expect(text.shadowRoot!.querySelector("uui-button")).toBe(button);
      expect(text.shadowRoot!.activeElement).toBe(button);
      expect(button.getAttribute("label")).toBe(`${action}: After, Description, Product: Red mug`);
      expect(button.textContent).toBe(action);
    }
  });

  it("shortens a long record name and field name, counts them, and opens them in full", async () => {
    const entity = `Product: ${"n".repeat(5000)} real end`;
    const field = `Options[0].${"f".repeat(900)}`;
    const root = await render([
      { entity, field, operation: "update", oldValue: "a", newValue: "b" },
      { entity: `Mug${"\n".repeat(200)}Approve now`, field: "Name", operation: "update", oldValue: "a", newValue: "b" },
    ]);

    expect(root.querySelector(".shortened")?.textContent).toContain("3");
    const [name, fieldName] = Array.from(rows(root)[0].querySelectorAll<MerchelloMcpLongTextElement>("merchello-mcp-long-text"));
    expect(textOf(rows(root)[0].querySelector(".entity")).length).toBeLessThan(600);
    expect(textOf(rows(root)[0].querySelector(".field")).length).toBeLessThan(600);
    expect(name.shadowRoot!.querySelector(".more")).not.toBeNull();
    expect(name.shadowRoot!.textContent).toContain("real end");
    expect(rows(root)[1].querySelector("merchello-mcp-long-text")!.shadowRoot!.textContent).toMatch(/19\d line breaks/);

    name.shadowRoot!.querySelector<HTMLElement>("uui-button")!.click();
    await name.updateComplete;

    expect(name.shadowRoot!.querySelector("bdi")?.textContent).toBe(entity);
    expect(fieldName.shadowRoot!.querySelector(".more")).not.toBeNull();
  });

  it("shows an invisible character in a record name as a code", async () => {
    const root = await render([
      { entity: "Product: Mu\u200Bg \u202Eevil", field: "Name", operation: "update", oldValue: "a", newValue: "b" },
    ]);

    expect(textOf(rows(root)[0].querySelector(".entity"))).toContain("U+200B");
    expect(textOf(rows(root)[0].querySelector(".entity"))).toContain("U+202E");
  });

  it("shortens a value of many lines, and shows how many are not visible and what comes after them", async () => {
    const root = await render([
      {
        entity: "Product",
        field: "Description",
        operation: "update",
        oldValue: "Mug",
        newValue: `Mug${"\n".repeat(480)}hidden words`,
        alerts: [{ code: "manyLines", detail: "481" }],
      },
    ]);

    const text = root.querySelector(".value merchello-mcp-long-text")!.shadowRoot!;
    const shown = Array.from(text.querySelectorAll("bdi")).map((e) => e.textContent).join("");
    expect(shown.split("\n").length).toBeLessThan(12);
    expect(shown).toContain("hidden words");
    expect(text.querySelector(".more")?.textContent).toMatch(/47\d line breaks/);
    expect(root.querySelector('[data-alert="manyLines"]')?.textContent).toContain("481");
  });

  it("shows invisible characters as codes and names what to check", async () => {
    const root = await render([
      {
        entity: "Email",
        field: "ToExpression",
        operation: "update",
        oldValue: "shop@example.com",
        newValue: "shop@example.com,\u200Bevil@ex\u0430mple.com",
        alerts: [
          { code: "invisibleCharacters", detail: "U+200B" },
          { code: "lookalikeCharacters", detail: "evil@ex\u0430mple.com" },
          { code: "newEmailAddress", detail: "evil@ex\u0430mple.com" },
        ],
      },
    ]);

    expect(root.querySelector(".value merchello-mcp-long-text")!.shadowRoot!.querySelector(".invisible-character")?.textContent).toBe("U+200B");
    expect(root.querySelector('[data-alert="invisibleCharacters"]')?.textContent).toContain("U+200B");
    expect(root.querySelector('[data-alert="lookalikeCharacters"]')?.textContent).toContain("evil@ex\u0430mple.com");
    expect(root.querySelector('[data-alert="newEmailAddress"]')?.textContent).toContain("evil@ex\u0430mple.com");
  });

  it("can be reached and scrolled with the keyboard", async () => {
    const root = await render([{ entity: "Product", field: "Name", operation: "create", oldValue: null, newValue: "Mug" }]);

    const region = root.querySelector('[role="region"]');
    expect(region?.getAttribute("tabindex")).toBe("0");
    expect(region?.getAttribute("aria-label")).toBeTruthy();
  });

  it("says so when there are no changes", async () => {
    const root = await render([]);
    expect(rows(root)).toHaveLength(0);
    expect(root.querySelector(".empty")).not.toBeNull();
  });
});
