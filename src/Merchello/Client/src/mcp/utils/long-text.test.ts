import { describe, expect, it } from "vitest";
import { LONG_TEXT_LENGTH, LONG_TEXT_LINES, shortenText } from "@mcp/utils/long-text.js";

describe("shortenText", () => {
  it.each([
    ["short text", "Mug"],
    ["text at the length limit", "a".repeat(LONG_TEXT_LENGTH)],
    ["text at the line limit", "a\n".repeat(LONG_TEXT_LINES - 1) + "a"],
  ])("leaves %s alone", (_name, value) => {
    expect(shortenText(value)).toBeNull();
  });

  it.each([
    ["one long line", "a".repeat(5000)],
    ["empty lines", "Mug" + "\n".repeat(480) + "x"],
    ["Windows lines", "Mug" + "\r\n".repeat(480) + "x"],
    ["old Mac lines", "Mug" + "\r".repeat(480) + "x"],
    ["one line more than the limit", "a\n".repeat(LONG_TEXT_LINES) + "a"],
    ["long lines", ("a".repeat(400) + "\n").repeat(20)],
    ["pairs of code units", "\u{1F600}".repeat(1000)],
    ["pairs after an odd start", "a" + "\u{1F600}".repeat(1000)],
  ])("keeps the start and the end of %s and counts the rest", (_name, value) => {
    const short = shortenText(value)!;
    const hidden = value.slice(short.start.length, value.length - short.end.length);

    expect(value.startsWith(short.start)).toBe(true);
    expect(value.endsWith(short.end)).toBe(true);
    expect(short.hiddenCharacters).toBe(hidden.length);
    expect(short.hiddenLines).toBe(hidden.split(/\r\n|[\n\r]/).length - 1);
    expect(`${short.start}${short.end}`.split(/\r\n|[\n\r]/).length).toBeLessThanOrEqual(LONG_TEXT_LINES);
    expect(short.start.length + short.end.length).toBeLessThan(LONG_TEXT_LENGTH);
    expect(short.end.length).toBeGreaterThan(0);
    // No half of a character
    expect(short.start + short.end).not.toMatch(/\p{Cs}/u);
  });
});
