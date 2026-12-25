const PACKAGE_ROOT = "/App_Plugins/Merchello/";

/**
 * Gives a script of the package the same `?v=` as the checkout itself has, so that after an upgrade a browser or CDN
 * never runs the new checkout with an old payment adapter. Any other URL stays as it is.
 */
export function withAssetVersion(src: string, checkoutUrl: string = import.meta.url): string {
  if (!src.toLowerCase().startsWith(PACKAGE_ROOT.toLowerCase()) || /[?#]/.test(src)) {
    return src;
  }
  const version = new URL(checkoutUrl).searchParams.get("v");
  return version ? `${src}?v=${encodeURIComponent(version)}` : src;
}
