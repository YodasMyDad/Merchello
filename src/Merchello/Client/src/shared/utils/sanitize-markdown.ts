import { marked } from "marked";
import DOMPurify from "dompurify";

export interface RenderSafeMarkdownOptions {
  openLinksInNewTab?: boolean;
}

/**
 * Elements Markdown itself produces. Everything else (forms, inputs, buttons, images, media, iframes,
 * SVG, image maps, generic containers) is dropped, so untrusted text such as order notes cannot render
 * interactive or remote-loading UI inside the backoffice.
 */
const ALLOWED_TAGS: string[] = [
  "p",
  "br",
  "strong",
  "em",
  "del",
  "code",
  "pre",
  "blockquote",
  "ul",
  "ol",
  "li",
  "a",
  "h1",
  "h2",
  "h3",
  "h4",
  "h5",
  "h6",
  "hr",
  "table",
  "thead",
  "tbody",
  "tr",
  "th",
  "td",
];

/**
 * `href`/`title` for links, plus the two inert presentational attributes Markdown emits
 * (`start` on ordered lists, `align` on table cells). No `style`, `class`, `id`, `name`, `data-*` or `aria-*`.
 */
const ALLOWED_ATTR: string[] = ["href", "title", "start", "align"];

/**
 * Only http(s), mailto, tel and same-origin relative URLs. Any other scheme is rejected, as are
 * protocol-relative (`//host`, `/\host`) URLs, which would leave the backoffice origin.
 */
const ALLOWED_URI_REGEXP = /^(?:(?:https?|mailto|tel):|(?![a-z][a-z0-9+.-]*:)(?![/\\]{2}))/i;

/**
 * Parses Markdown and sanitizes it via DOMPurify directly into a DOM DocumentFragment,
 * hardening anchor attributes on live DOM nodes rather than regex-mutating HTML strings.
 */
export function renderSafeMarkdownFragment(
  markdown: string | null | undefined,
  options?: RenderSafeMarkdownOptions,
): DocumentFragment {
  const emptyFragment = document.createDocumentFragment();
  if (!markdown) {
    return emptyFragment;
  }

  const parsed = marked.parse(markdown, {
    breaks: true,
    gfm: true,
    async: false,
  }) as string;

  const sanitized = DOMPurify.sanitize(parsed, {
    RETURN_DOM_FRAGMENT: true,
    ALLOWED_TAGS,
    ALLOWED_ATTR,
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: false,
    ALLOWED_URI_REGEXP,
    FORBID_ATTR: ["target", "rel"],
  });

  if (!sanitized) {
    return emptyFragment;
  }

  if (options?.openLinksInNewTab) {
    sanitized.querySelectorAll("a[href]").forEach((anchor) => {
      anchor.setAttribute("target", "_blank");
      anchor.setAttribute("rel", "noopener noreferrer");
    });
  }

  return sanitized;
}
