export type MeasurementSystem = 0 | 10 | "Metric" | "Imperial";

export const KG_TO_LB = 2.2046226218;
export const CM_TO_IN = 0.3937007874;

export function isImperialSystem(system: MeasurementSystem | number | null | undefined): boolean {
  return system === 10 || system === "Imperial";
}

export function getWeightUnitLabel(system: MeasurementSystem | null | undefined): "kg" | "lb" {
  return isImperialSystem(system) ? "lb" : "kg";
}

export function getLengthUnitLabel(system: MeasurementSystem | null | undefined): "cm" | "in" {
  return isImperialSystem(system) ? "in" : "cm";
}

/**
 * Converts canonical metric weight (kg) to display unit (kg or lb).
 */
export function kgToDisplayWeight(
  kg: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 2,
): number | null {
  if (kg == null || Number.isNaN(kg)) return null;
  const converted = isImperialSystem(system) ? kg * KG_TO_LB : kg;
  return roundTo(converted, decimals);
}

/**
 * Converts display weight (kg or lb) back to canonical metric weight (kg).
 */
export function displayWeightToKg(
  value: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 4,
): number | null {
  if (value == null || Number.isNaN(value)) return null;
  const kg = isImperialSystem(system) ? value / KG_TO_LB : value;
  return roundTo(kg, decimals);
}

/**
 * Converts canonical metric length (cm) to display unit (cm or in).
 */
export function cmToDisplayLength(
  cm: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 2,
): number | null {
  if (cm == null || Number.isNaN(cm)) return null;
  const converted = isImperialSystem(system) ? cm * CM_TO_IN : cm;
  return roundTo(converted, decimals);
}

/**
 * Converts display length (cm or in) back to canonical metric length (cm).
 */
export function displayLengthToCm(
  value: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 4,
): number | null {
  if (value == null || Number.isNaN(value)) return null;
  const cm = isImperialSystem(system) ? value / CM_TO_IN : value;
  return roundTo(cm, decimals);
}

export function formatWeight(
  kg: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 2,
): string {
  const display = kgToDisplayWeight(kg, system, decimals);
  if (display == null) return "-";
  return `${display} ${getWeightUnitLabel(system)}`;
}

export function formatDimensions(
  lengthCm: number | null | undefined,
  widthCm: number | null | undefined,
  heightCm: number | null | undefined,
  system: MeasurementSystem | null | undefined,
  decimals = 1,
): string {
  const l = cmToDisplayLength(lengthCm, system, decimals);
  const w = cmToDisplayLength(widthCm, system, decimals);
  const h = cmToDisplayLength(heightCm, system, decimals);
  if (l == null && w == null && h == null) return "-";
  return `${l ?? 0} × ${w ?? 0} × ${h ?? 0} ${getLengthUnitLabel(system)}`;
}

function roundTo(value: number, decimals: number): number {
  const factor = Math.pow(10, decimals);
  return Math.round(value * factor) / factor;
}
