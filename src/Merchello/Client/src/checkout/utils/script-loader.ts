function isPayPalSdkUrl(src: string): boolean {
  try {
    const parsed = new URL(src, window.location.origin);
    return parsed.hostname.endsWith("paypal.com") && parsed.pathname.includes("/sdk/js");
  } catch {
    return src.includes("paypal.com/sdk/js");
  }
}

export function loadScript(src: string | null | undefined): Promise<void> {
  if (!src) {
    return Promise.resolve();
  }

  if (!window.__merchelloScriptPromises) {
    window.__merchelloScriptPromises = new Map<string, Promise<void>>();
  }
  const scriptPromises = window.__merchelloScriptPromises;

  const existingPromise = scriptPromises.get(src);
  if (existingPromise) {
    return existingPromise;
  }

  const allScripts = Array.from(document.querySelectorAll<HTMLScriptElement>("script[src]"));
  const existingScript = allScripts.find(
    (script) => script.getAttribute("src") === src || script.src === src,
  );
  if (existingScript) {
    const resolved = Promise.resolve();
    scriptPromises.set(src, resolved);
    return resolved;
  }

  // PayPal JS SDK binds currency at script-load time via query params (?currency=EUR).
  // If a PayPal SDK script for a different currency/config is already loaded, tear it down first.
  if (isPayPalSdkUrl(src)) {
    for (const script of allScripts) {
      const existingSrc = script.getAttribute("src") ?? script.src;
      if (existingSrc && isPayPalSdkUrl(existingSrc) && existingSrc !== src) {
        script.remove();
        scriptPromises.delete(existingSrc);
      }
    }
    const win = window as unknown as Record<string, unknown>;
    if ("paypal" in win) {
      delete win.paypal;
    }
  }

  const promise = new Promise<void>((resolve, reject) => {
    const script = document.createElement("script");
    script.src = src;
    script.async = true;
    script.onload = () => resolve();
    script.onerror = () => {
      scriptPromises.delete(src);
      script.remove();
      reject(new Error(`Failed to load script: ${src}`));
    };
    document.head.appendChild(script);
  });

  scriptPromises.set(src, promise);
  return promise;
}

export function waitForGlobal<T = unknown>(path: string, timeoutMs = 10000): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const parts = path.split(".");
    const read = (): unknown => {
      let current: unknown = window;
      for (const part of parts) {
        if (current === null || current === undefined || typeof current !== "object") {
          return undefined;
        }
        current = (current as Record<string, unknown>)[part];
      }
      return current;
    };

    const initial = read();
    if (initial !== undefined && initial !== null) {
      resolve(initial as T);
      return;
    }

    const startTime = Date.now();
    const interval = window.setInterval(() => {
      const value = read();
      if (value !== undefined && value !== null) {
        window.clearInterval(interval);
        resolve(value as T);
      } else if (Date.now() - startTime > timeoutMs) {
        window.clearInterval(interval);
        reject(new Error(`Timeout waiting for ${path}`));
      }
    }, 50);
  });
}
