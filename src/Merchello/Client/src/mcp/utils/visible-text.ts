import { html, nothing, type TemplateResult } from "@umbraco-cms/backoffice/external/lit";
import { localizeTerm } from "@localization/utils/localize.js";

export interface VisibleTextPart {
  text: string;
  isInvisible: boolean;
}

/**
 * Characters that take no space on screen, look like a normal space, or change the reading order.
 * Keep in step with McpProposalValueInspector.IsInvisible in C#. Space, tab and line breaks are not included.
 */
const INVISIBLE_CHARACTERS =
  /(?![ \t\n\r])[\p{Cc}\p{Cf}\p{Cs}\p{Co}\p{Cn}\p{Zl}\p{Zp}\p{Zs}\u034F\u115F\u1160\u17B4\u17B5\u180B-\u180F\u2800\u3164\uFE00-\uFE0F\uFFA0\uFFFD\u{E0100}-\u{E01EF}]/gu;

const SYMBOL = /^(?!\u2800)(?:[\u00A9\u00AE\u203C\u2049]|(?![\0-\u20FF])[\p{So}\p{Sm}])$/u;
const SKIN_TONE = /^[\u{1F3FB}-\u{1F3FF}]$/u;
const JOINING_SCRIPTS = [
  /^(?=[\p{L}\p{Mn}\p{Mc}])[\u0600-\u08FF\uFB50-\uFDFF\uFE70-\uFEFE]$/u,
  /^(?=[\p{L}\p{Mn}\p{Mc}])[\u0900-\u0DFF]$/u,
  /^(?=[\p{L}\p{Mn}\p{Mc}])[\u1000-\u109F]$/u,
  /^(?=[\p{L}\p{Mn}\p{Mc}])[\u1780-\u17FF]$/u,
];

/**
 * Whether the character joins emoji, or is a sign that Persian and Indic spelling needs between two letters. There it
 * changes what is on screen, so it is not hidden. Keep in step with McpProposalValueInspector.JoinsNeighbours in C#.
 */
function joinsNeighbours(value: string, index: number, character: string): boolean {
  const previous = Array.from(value.slice(Math.max(0, index - 2), index)).pop() ?? "";
  const next = Array.from(value.slice(index + character.length, index + character.length + 2))[0] ?? "";
  if (character === "\uFE0E" || character === "\uFE0F") {
    return SYMBOL.test(previous) || (next === "\u20E3" && /^[0-9#*]$/.test(previous));
  }
  if (character !== "\u200C" && character !== "\u200D") {
    return false;
  }
  if (character === "\u200D" && SYMBOL.test(next)) {
    return SYMBOL.test(previous) || previous === "\uFE0F" || SKIN_TONE.test(previous);
  }
  return JOINING_SCRIPTS.some((script) => script.test(previous) && script.test(next));
}

export function splitInvisibleCharacters(value: string): VisibleTextPart[] {
  const parts: VisibleTextPart[] = [];
  let end = 0;
  for (const match of value.matchAll(INVISIBLE_CHARACTERS)) {
    if (joinsNeighbours(value, match.index, match[0])) {
      continue;
    }
    if (match.index > end) {
      parts.push({ text: value.slice(end, match.index), isInvisible: false });
    }
    const code = match[0].codePointAt(0) ?? 0;
    parts.push({ text: `U+${code.toString(16).toUpperCase().padStart(4, "0")}`, isInvisible: true });
    end = match.index + match[0].length;
  }
  if (end < value.length) {
    parts.push({ text: value.slice(end), isInvisible: false });
  }
  return parts;
}

/**
 * Text from an assistant or from the store, with every invisible character shown as its code.
 * Lit escapes the text. Style the codes with `visibleTextStyles`.
 */
export function renderVisibleText(host: HTMLElement, value: string | null | undefined): TemplateResult | typeof nothing {
  if (!value) return nothing;
  return html`<bdi>${splitInvisibleCharacters(value).map((part) =>
    part.isInvisible
      ? html`<span
          class="invisible-character"
          title=${localizeTerm(host, "merchelloMcp_invisibleCharacterTitle", "Invisible character %0%", part.text)}
          >${part.text}</span
        >`
      : part.text,
  )}</bdi>`;
}
