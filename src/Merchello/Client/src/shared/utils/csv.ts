/**
 * CSV column definition for mapping data to CSV columns
 */
export interface CsvColumn<T> {
  /** Column header text */
  header: string;
  /** Function to extract value from data item */
  accessor: (item: T) => string | number | null | undefined;
}

const CSV_FORMULA_PREFIX_REGEX = /^[=+\-@\t\r]/;

/**
 * Escape a value for CSV format.
 * Neutralizes spreadsheet formula injection (CWE-1236).
 * Wraps in quotes if contains comma, quote, carriage return, or newline.
 * Doubles any quotes within the value.
 */
function escapeValue(value: string | number | null | undefined): string {
  if (value === null || value === undefined) {
    return "";
  }

  let stringValue = String(value);

  // Neutralize formula injection in spreadsheet applications (Excel, Sheets, Calc)
  if (CSV_FORMULA_PREFIX_REGEX.test(stringValue)) {
    stringValue = `'${stringValue}`;
  }

  // If contains special characters, wrap in quotes and escape internal quotes
  if (
    stringValue.includes(",") ||
    stringValue.includes('"') ||
    stringValue.includes("\n") ||
    stringValue.includes("\r")
  ) {
    return `"${stringValue.replace(/"/g, '""')}"`;
  }

  return stringValue;
}

/**
 * Generate CSV content from an array of data items.
 * @param data - Array of data items to convert
 * @param columns - Column definitions for the CSV
 * @returns CSV content as a string
 */
export function generateCsv<T>(data: T[], columns: CsvColumn<T>[]): string {
  // Generate header row
  const headerRow = columns.map((col) => escapeValue(col.header)).join(",");

  // Generate data rows
  const dataRows = data.map((item) =>
    columns.map((col) => escapeValue(col.accessor(item))).join(",")
  );

  return [headerRow, ...dataRows].join("\n");
}

/**
 * Trigger a CSV file download in the browser.
 * @param content - CSV content as a string
 * @param filename - Name for the downloaded file
 */
export function downloadCsv(content: string, filename: string): void {
  // Create blob with UTF-8 BOM for Excel compatibility
  const bom = "\uFEFF";
  const blob = new Blob([bom + content], { type: "text/csv;charset=utf-8;" });

  // Create download link
  const link = document.createElement("a");
  const url = URL.createObjectURL(blob);

  link.setAttribute("href", url);
  link.setAttribute("download", filename);
  link.style.visibility = "hidden";

  document.body.appendChild(link);
  link.addEventListener("click", (event) => event.stopPropagation(), { once: true });
  link.click();
  document.body.removeChild(link);

  // Clean up
  URL.revokeObjectURL(url);
}

/**
 * Format a date string for CSV export in unambiguous ISO YYYY-MM-DD format.
 * @param dateString - ISO date string to format
 * @returns Formatted date string (YYYY-MM-DD) or the original string if invalid
 */
export function formatDateForCsv(dateString: string): string {
  const date = new Date(dateString);
  if (Number.isNaN(date.getTime())) {
    return dateString;
  }

  const year = date.getUTCFullYear();
  const month = String(date.getUTCMonth() + 1).padStart(2, "0");
  const day = String(date.getUTCDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
}
