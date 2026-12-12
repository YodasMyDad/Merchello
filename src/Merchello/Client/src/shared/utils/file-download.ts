/**
 * Triggers a browser file download for a fetched Blob with Umbraco v17 router-slot bypass
 * and deferred object URL cleanup.
 */
export function triggerBlobDownload(blob: Blob, filename: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = filename;
  link.style.display = "none";
  link.setAttribute("data-router-slot", "disabled");
  link.addEventListener(
    "click",
    (event) => {
      event.stopPropagation();
      event.stopImmediatePropagation();
    },
    { once: true },
  );
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
