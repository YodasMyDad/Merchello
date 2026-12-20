import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbPagedModel, UmbRepositoryResponse } from "@umbraco-cms/backoffice/repository";
import type { UmbSearchProvider, UmbSearchRequestArgs } from "@umbraco-cms/backoffice/search";
import { MerchelloApi } from "@api/merchello-api.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";
import { mapBackofficeGlobalSearchItem } from "@search/utils/global-search-routing.js";
import type { MerchelloSearchResultItemModel } from "@search/types/global-search.types.js";

export class MerchelloSearchProvider
  extends UmbControllerBase
  implements UmbSearchProvider<MerchelloSearchResultItemModel, UmbSearchRequestArgs>
{
  #abortController?: AbortController;
  #notificationContext?: UmbNotificationContext;

  constructor(host: UmbControllerHost) {
    super(host);
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  async search(
    args: UmbSearchRequestArgs,
  ): Promise<UmbRepositoryResponse<UmbPagedModel<MerchelloSearchResultItemModel>>> {
    this.#abortController?.abort();

    const query = args.query?.trim() ?? "";
    if (!query) {
      this.#abortController = undefined;
      return { data: { total: 0, items: [] } };
    }

    const controller = new AbortController();
    this.#abortController = controller;

    const { data, error, aborted } = await MerchelloApi.searchBackofficeGlobal(
      {
        query,
        skip: args.paging?.skip ?? 0,
        take: args.paging?.take ?? 20,
      },
      { signal: controller.signal },
    );

    if (aborted || controller.signal.aborted) {
      return { data: { total: 0, items: [] } };
    }

    if (error || !data) {
      const headline =
        lookupLocalizedTerm("merchelloShared_searchFailedHeadline") ?? "Search failed";
      const fallbackMessage =
        lookupLocalizedTerm("merchelloShared_searchFailedMessage") ??
        "Unable to search Merchello right now.";
      const resolvedError =
        error instanceof Error ? error : new Error(fallbackMessage);
      this.#notificationContext?.peek("danger", {
        data: {
          headline,
          message: resolvedError.message || fallbackMessage,
        },
      });
      return {
        data: { total: 0, items: [] },
        error: resolvedError,
      };
    }

    return {
      data: {
        total: data.total,
        items: data.items.map(mapBackofficeGlobalSearchItem),
      },
    };
  }

  override destroy(): void {
    this.#abortController?.abort();
    this.#abortController = undefined;
    super.destroy();
  }
}

export { MerchelloSearchProvider as api };
