import { describe, expect, it } from "vitest";
import type { StoreDomainDto } from "@stores/types/store.types.js";
import {
  applyIdChanges,
  buildDomainChanges,
  getIdChanges,
  mergeDomainEdits,
  toDomainDraft,
  type StoreDomainDraft,
} from "@stores/utils/store-changes.js";

function domain(id: string, isPrimary = false, hostname = `${id}.example`): StoreDomainDto {
  return { id, storeId: "s", umbracoRootKey: null, hostname, pathPrefix: null, culture: null, isPrimary };
}

const input = (hostname: string, isPrimary = false) => ({
  umbracoRootKey: null,
  hostname,
  pathPrefix: null,
  culture: null,
  isPrimary,
});

const summarize = (rows: StoreDomainDraft[]): string[] =>
  rows.map((row) => `${row.id ?? "new"}:${row.hostname}${row.isPrimary ? "*" : ""}`);

describe("getIdChanges", () => {
  it("compares IDs without looking at case", () => {
    expect(getIdChanges(["A", "b"], ["a", "c"])).toEqual({ added: ["c"], removed: ["b"] });
    expect(getIdChanges(undefined, ["a"])).toEqual({ added: ["a"], removed: [] });
  });
});

describe("applyIdChanges", () => {
  it("keeps what a colleague saved and makes the user's changes on top", () => {
    const changes = getIdChanges(["a", "b"], ["A", "c"]);
    expect(applyIdChanges(["a", "B", "colleague"], changes)).toEqual(["a", "colleague", "c"]);
    expect(applyIdChanges(["a", "C"], changes)).toEqual(["a", "C"]);
  });
});

describe("buildDomainChanges", () => {
  it("returns only added, edited and removed rows", () => {
    const loaded = [domain("a", true), domain("b"), domain("c")];
    const [a, , c] = loaded.map(toDomainDraft);

    expect(buildDomainChanges(loaded, [a!, { ...c!, hostname: " new.example " }, { hostname: "d.example", isPrimary: false }])).toEqual([
      { id: "b", expectedValue: input("b.example") },
      { id: "c", value: input("new.example"), expectedValue: input("c.example") },
      { value: input("d.example") },
    ]);
    expect(buildDomainChanges(loaded, loaded.map(toDomainDraft))).toEqual([]);
  });
});

describe("mergeDomainEdits", () => {
  const loaded = [domain("a", true), domain("b"), domain("c")];
  const drafts = loaded.map(toDomainDraft);

  it("shows what a colleague changed, added and removed", () => {
    const live = [domain("a", false), domain("b", true, "anna.example"), domain("d")];
    expect(summarize(mergeDomainEdits(loaded, drafts, live))).toEqual(["a:a.example", "b:anna.example*", "d:d.example"]);
  });

  it("keeps the user's own edits, removals and new rows", () => {
    const current = [drafts[0]!, { ...drafts[1]!, hostname: "ben.example" }, { hostname: "new.example", isPrimary: false }];
    const live = [domain("a", true), domain("b", false, "anna.example"), domain("c")];
    expect(summarize(mergeDomainEdits(loaded, current, live))).toEqual(["a:a.example*", "b:ben.example", "new:new.example"]);
  });

  it("keeps an edited row that somebody else removed, as a new one", () => {
    const current = [drafts[0]!, { ...drafts[1]!, hostname: "ben.example" }, drafts[2]!];
    expect(summarize(mergeDomainEdits(loaded, current, [domain("a", true)]))).toEqual(["a:a.example*", "new:ben.example"]);
  });

  it("keeps the primary domain the user chose", () => {
    const live = [domain("a"), domain("b", true), domain("c")];
    const chooseC = drafts.map((row) => ({ ...row, isPrimary: row.id === "c" }));
    expect(summarize(mergeDomainEdits(loaded, chooseC, live))).toEqual(["a:a.example", "b:b.example", "c:c.example*"]);

    const chooseNew = [...drafts.map((row) => ({ ...row, isPrimary: false })), { hostname: "new.example", isPrimary: true }];
    expect(summarize(mergeDomainEdits(loaded, chooseNew, live)).pop()).toBe("new:new.example*");
  });
});
