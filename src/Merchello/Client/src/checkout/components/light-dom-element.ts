import { LitElement } from "lit";

/**
 * Base class for checkout web components using Light DOM so Tailwind CSS,
 * browser autofill, and third-party payment SDK iframes work natively.
 */
export abstract class LightDomElement extends LitElement {
  protected override createRenderRoot(): HTMLElement {
    return this;
  }
}
