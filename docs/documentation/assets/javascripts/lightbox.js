/* Interactive zero-dependency click-to-zoom lightbox for Merchello Docs */
(function () {
  let overlay = null;
  let imgEl = null;
  let captionEl = null;

  function ensureOverlay() {
    if (overlay) return;
    overlay = document.createElement("div");
    overlay.className = "merch-lightbox";
    overlay.setAttribute("role", "dialog");
    overlay.setAttribute("aria-modal", "true");
    overlay.setAttribute("aria-label", "Screenshot preview");

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "merch-lightbox__close";
    closeBtn.setAttribute("aria-label", "Close preview");
    closeBtn.textContent = "\u00d7";

    const inner = document.createElement("div");
    inner.className = "merch-lightbox__inner";

    imgEl = document.createElement("img");
    imgEl.className = "merch-lightbox__img";
    imgEl.alt = "";

    captionEl = document.createElement("div");
    captionEl.className = "merch-lightbox__caption";

    inner.append(imgEl, captionEl);
    overlay.append(closeBtn, inner);
    document.body.appendChild(overlay);

    const close = () => {
      overlay.classList.remove("is-open");
      document.body.style.overflow = "";
    };

    closeBtn.addEventListener("click", close);
    overlay.addEventListener("click", (e) => {
      if (e.target === overlay) close();
    });
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && overlay.classList.contains("is-open")) {
        close();
      }
    });
  }

  function openLightbox(src, alt, caption) {
    ensureOverlay();
    imgEl.src = src;
    imgEl.alt = alt || "";
    captionEl.textContent = caption || alt || "";
    captionEl.style.display = captionEl.textContent ? "block" : "none";
    overlay.classList.add("is-open");
    document.body.style.overflow = "hidden";
  }

  function bindScreenshots() {
    const imgs = document.querySelectorAll(
      ".merch-shot img, .md-typeset figure img, .md-typeset img.zoomable"
    );
    imgs.forEach((img) => {
      if (img.dataset.merchLightboxBound === "1") return;
      img.dataset.merchLightboxBound = "1";
      img.addEventListener("click", (e) => {
        if (img.closest("a")) return;
        e.preventDefault();
        const figure = img.closest("figure");
        const figcaption = figure ? figure.querySelector("figcaption") : null;
        const caption = figcaption ? figcaption.textContent.trim() : img.alt;
        openLightbox(img.currentSrc || img.src, img.alt, caption);
      });
    });
  }

  if (typeof document$ !== "undefined") {
    document$.subscribe(bindScreenshots);
  } else if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", bindScreenshots);
  } else {
    bindScreenshots();
  }
})();
