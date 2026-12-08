export interface ConfiguredLanguageDto {
  isoCode: string;
  cultureName: string;
  isDefault: boolean;
}

export interface LanguagesOverviewDto {
  isMultiLanguage: boolean;
  defaultCulture: string;
  languages: ConfiguredLanguageDto[];
}

export interface OptionTranslationItemDto {
  productOptionId: string;
  name?: string | null;
}

export interface OptionValueTranslationItemDto {
  productOptionValueId: string;
  name?: string | null;
  fullName?: string | null;
}

export interface ProductRootTranslationDto {
  productRootId: string;
  culture: string;
  rootName?: string | null;
  rootUrl?: string | null;
  pageTitle?: string | null;
  metaDescription?: string | null;
  description?: string | null;
  elementPropertyDataJson?: string | null;
  optionTranslations: OptionTranslationItemDto[];
  optionValueTranslations: OptionValueTranslationItemDto[];
}

export interface SimpleEntityTranslationDto {
  entityId: string;
  culture: string;
  name?: string | null;
}

export interface EmailConfigurationTranslationDto {
  emailConfigurationId: string;
  culture: string;
  subjectExpression?: string | null;
  templatePath?: string | null;
  bodyTemplate?: string | null;
}
