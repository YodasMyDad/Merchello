import { css } from "@umbraco-cms/backoffice/external/lit";

/**
 * Shared style for a `uui-badge` in the `extra` slot of a `uui-tab`.
 * The tab group cuts off what sticks out of a tab, so the tab gets extra room, where the badge stands beside the label.
 * There is room for four digits; set `--merchello-tab-badge-room` on the tab group for a longer text.
 */
export const tabBadgeStyles = css`
  uui-tab:has(uui-badge) {
    display: flex;
    /* The 6px at the top leave room for the jump of a badge with "attention" */
    --uui-badge-inset: var(--uui-size-2) auto auto calc(100% - var(--uui-size-5) + var(--uui-size-1));
  }

  /* Room and not padding: the tab group measures a tab again only when its content becomes wider */
  uui-tab:has(uui-badge)::after {
    content: "";
    flex: none;
    width: var(--merchello-tab-badge-room, var(--uui-size-10));
  }
`;
