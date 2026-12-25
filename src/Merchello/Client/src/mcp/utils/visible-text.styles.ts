import { css } from "@umbraco-cms/backoffice/external/lit";

export const visibleTextStyles = css`
  .invisible-character {
    display: inline-block;
    margin: 0 1px;
    padding: 0 4px;
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-danger-standalone);
    color: var(--uui-color-danger-contrast);
    font-family: var(--uui-font-monospace, monospace);
    font-size: 0.75em;
    font-weight: 600;
    user-select: none;
  }
`;
