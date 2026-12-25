import { html, nothing, type ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";
import "@shared/components/load-error.element.js";

interface MissingChoices {
  message: string;
  load: () => unknown;
}

/**
 * Says that choices of a form (countries, tags, languages) could not be loaded, with a button to load them again.
 * An empty list alone looks as if there is nothing to choose. The form itself can still be saved.
 */
export class MerchelloMissingChoicesController {
  #host: ReactiveControllerHost;
  #missing = new Map<string, MissingChoices>();

  constructor(host: ReactiveControllerHost) {
    this.#host = host;
  }

  /** Call after every load with its error, or with undefined when it worked. */
  report(name: string, error: Error | undefined, load: () => unknown): void {
    if (!error) {
      this.clear(name);
      return;
    }
    this.#missing.set(name, { message: error.message, load });
    this.#host.requestUpdate();
  }

  /** Call when other choices are needed now, for example the regions of another country. */
  clear(name: string): void {
    if (this.#missing.delete(name)) this.#host.requestUpdate();
  }

  #loadAgain = (): void => {
    for (const { load } of [...this.#missing.values()]) load();
  };

  render(): unknown {
    if (this.#missing.size === 0) return nothing;
    const messages = [...new Set([...this.#missing.values()].map(({ message }) => message))];
    return html`<merchello-load-error
      can-save
      .message=${messages.join(" ")}
      @retry=${this.#loadAgain}></merchello-load-error>`;
  }
}
