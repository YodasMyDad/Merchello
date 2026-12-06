/**
 * Lightweight bridge contracts allowing Merchello workspace contexts to expose
 * live draft mutations and save actions to backoffice extensions (including Umbraco.AI
 * entity adapters and prompt property actions) without introducing hard dependencies.
 */

export interface MerchelloFieldChangeResult {
  success: boolean;
  error?: string;
}

export type MerchelloFieldChangeHandler = (
  path: string,
  value: unknown,
) => MerchelloFieldChangeResult | Promise<MerchelloFieldChangeResult>;

export type MerchelloSaveHandler = () => Promise<void>;
