import { MerchelloApi } from "@api/merchello-api.js";
import type { LanguagesOverviewDto } from "@localization/types/localization.types.js";

type LanguagesListener = (overview: LanguagesOverviewDto) => void;

const defaultOverview: LanguagesOverviewDto = {
  isMultiLanguage: false,
  defaultCulture: "en-US",
  languages: [{ isoCode: "en-US", cultureName: "English (United States)", isDefault: true }],
};

let cachedOverview: LanguagesOverviewDto | null = null;
let loadingPromise: Promise<LanguagesOverviewDto> | null = null;
const listeners = new Set<LanguagesListener>();

function notifyListeners(overview: LanguagesOverviewDto): void {
  listeners.forEach((listener) => {
    try {
      listener(overview);
    } catch {
      // Keep other subscribers unaffected if one throws.
    }
  });
}

function normalizeOverview(raw: LanguagesOverviewDto | null | undefined): LanguagesOverviewDto {
  if (!raw || !Array.isArray(raw.languages) || raw.languages.length === 0) {
    return { ...defaultOverview, languages: [...defaultOverview.languages] };
  }

  return {
    isMultiLanguage: raw.isMultiLanguage ?? raw.languages.length > 1,
    defaultCulture: raw.defaultCulture || raw.languages.find((l) => l.isDefault)?.isoCode || raw.languages[0].isoCode,
    languages: raw.languages,
  };
}

export async function getConfiguredLanguages(forceRefresh = false): Promise<LanguagesOverviewDto> {
  if (cachedOverview && !forceRefresh) {
    return cachedOverview;
  }

  if (loadingPromise && !forceRefresh) {
    return loadingPromise;
  }

  let currentPromise: Promise<LanguagesOverviewDto> | undefined;
  currentPromise = (async () => {
    try {
      const { data, error } = await MerchelloApi.getConfiguredLanguages();
      if (error || !data) {
        return cachedOverview ?? { ...defaultOverview, languages: [...defaultOverview.languages] };
      }

      cachedOverview = normalizeOverview(data);
      notifyListeners(cachedOverview);
      return cachedOverview;
    } finally {
      if (loadingPromise === currentPromise) {
        loadingPromise = null;
      }
    }
  })();

  loadingPromise = currentPromise;
  return currentPromise;
}

export async function refreshConfiguredLanguages(): Promise<LanguagesOverviewDto> {
  return getConfiguredLanguages(true);
}

export function applyConfiguredLanguages(overview: LanguagesOverviewDto): LanguagesOverviewDto {
  loadingPromise = null;
  cachedOverview = normalizeOverview(overview);
  notifyListeners(cachedOverview);
  return cachedOverview;
}

export function isMultiLanguageActive(): boolean {
  return cachedOverview?.isMultiLanguage ?? false;
}

export function getCachedLanguages(): LanguagesOverviewDto {
  return cachedOverview ?? defaultOverview;
}

export function subscribeLanguages(listener: LanguagesListener): () => void {
  listeners.add(listener);
  if (cachedOverview) {
    listener(cachedOverview);
  }
  return () => {
    listeners.delete(listener);
  };
}

export function preloadLanguages(): void {
  void getConfiguredLanguages();
}

export function resetLanguagesCache(): void {
  cachedOverview = null;
  loadingPromise = null;
  listeners.clear();
}
