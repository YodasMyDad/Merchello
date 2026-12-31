export interface ShortenedText {
  start: string;
  end: string;
  hiddenCharacters: number;
  hiddenLines: number;
}

/** Keep in step with LongValueLength and ManyLinesCount of McpProposalValueInspector in C#. */
export const LONG_TEXT_LENGTH = 500;
export const LONG_TEXT_LINES = 12;

const START_LENGTH = 300;
const START_LINES = 6;
const END_LENGTH = 100;
const END_LINES = 2;

/**
 * Splits a long text into its start and its end. The end is always kept, because that is where something can be hidden
 * behind many empty lines. Returns null for a text that is short enough to show in full.
 */
export function shortenText(value: string): ShortenedText | null {
  const breaks = [...value.matchAll(/\r\n|[\n\r]/g)];
  if (value.length <= LONG_TEXT_LENGTH && breaks.length < LONG_TEXT_LINES) {
    return null;
  }

  const afterLines = breaks.length >= START_LINES ? breaks[START_LINES - 1].index : value.length;
  const lastBreak = breaks.length >= END_LINES ? breaks[breaks.length - END_LINES] : null;
  const beforeLines = lastBreak ? lastBreak.index + lastBreak[0].length : 0;
  const start = value.slice(0, avoidHalfCharacter(value, Math.min(START_LENGTH, afterLines)));
  const end = value.slice(avoidHalfCharacter(value, Math.max(value.length - END_LENGTH, beforeLines, start.length)));
  const hidden = value.slice(start.length, value.length - end.length);
  return {
    start,
    end,
    hiddenCharacters: hidden.length,
    hiddenLines: hidden.match(/\r\n|[\n\r]/g)?.length ?? 0,
  };
}

function avoidHalfCharacter(value: string, index: number): number {
  const isInsidePair = /[\uD800-\uDBFF]/.test(value.charAt(index - 1)) && /[\uDC00-\uDFFF]/.test(value.charAt(index));
  return isInsidePair ? index + 1 : index;
}
