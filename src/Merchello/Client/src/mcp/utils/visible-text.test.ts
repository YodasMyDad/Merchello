import { describe, expect, it } from "vitest";
import { splitInvisibleCharacters } from "@mcp/utils/visible-text.js";

describe("splitInvisibleCharacters", () => {
  it("returns ordinary text in one part, line breaks and tabs included", () => {
    expect(splitInvisibleCharacters("Straße café\t日本語\nsecond line")).toEqual([
      { text: "Straße café\t日本語\nsecond line", isInvisible: false },
    ]);
  });

  it("returns nothing for empty text", () => {
    expect(splitInvisibleCharacters("")).toEqual([]);
  });

  it.each([
    ["zero width space", "\u200B", "U+200B"],
    ["right-to-left override", "\u202E", "U+202E"],
    ["no-break space", "\u00A0", "U+00A0"],
    ["soft hyphen", "\u00AD", "U+00AD"],
    ["line separator", "\u2028", "U+2028"],
    ["Hangul filler", "\u3164", "U+3164"],
    ["tag character", "\u{E0041}", "U+E0041"],
    ["null", "\u0000", "U+0000"],
    ["half of a surrogate pair", "\uD800", "U+D800"],
  ])("shows a %s as its code", (_name, character, code) => {
    expect(splitInvisibleCharacters(`a${character}b`)).toEqual([
      { text: "a", isInvisible: false },
      { text: code, isInvisible: true },
      { text: "b", isInvisible: false },
    ]);
  });

  it.each([
    ["joined emoji", "👨\u200D👩\u200D👧 family mug"],
    ["joined emoji with a skin tone", "👩🏽\u200D💻"],
    ["emoji with a variation sign", "❤\uFE0F mug, 1\uFE0F\u20E3, ❤\uFE0F\u200D🔥"],
    ["Persian", "می\u200Cخواهم"],
    ["Hindi", "क्\u200Dष"],
  ])("leaves the joining signs of %s alone", (_name, value) => {
    expect(splitInvisibleCharacters(value)).toEqual([{ text: value, isInvisible: false }]);
  });

  it.each([
    ["between Latin letters", "a\u200Db", "U+200D"],
    ["next to one emoji", "👨\u200D x", "U+200D"],
    ["at the end of a Persian word", "می\u200C", "U+200C"],
    ["between a Persian and a Latin letter", "می\u200Ca", "U+200C"],
    ["after a letter", "a\uFE0F", "U+FE0F"],
    ["twice after an emoji", "❤\uFE0F\uFE0F", "U+FE0F"],
  ])("shows a joining sign %s", (_name, value, code) => {
    expect(splitInvisibleCharacters(value).filter((p) => p.isInvisible).map((p) => p.text)).toEqual([code]);
  });

  it("shows every one of a series", () => {
    expect(splitInvisibleCharacters("\u200B\u200Bx").map((p) => p.text)).toEqual(["U+200B", "U+200B", "x"]);
  });
});
