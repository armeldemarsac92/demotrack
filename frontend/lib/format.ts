const numbers = new Intl.NumberFormat("fr-FR");
const dates = new Intl.DateTimeFormat("fr-FR", { dateStyle: "long", timeZone: "UTC" });
const months = new Intl.DateTimeFormat("fr-FR", { month: "long", year: "numeric", timeZone: "UTC" });

export function formatNumber(value?: number | null) {
  return value == null ? "Indisponible" : numbers.format(value);
}

export function formatDate(value?: string | null, precision?: string | null) {
  if (!value) return "Inconnue";
  if (precision === "year") value = value.slice(0, 4);
  if (precision === "month") value = value.slice(0, 7);
  if (/^\d{4}$/.test(value)) return value;
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "Inconnue";
  return /^\d{4}-\d{2}$/.test(value) ? months.format(date) : dates.format(date);
}

export function normalizeStatus(value: string) {
  return value.trim().replace(/([a-z])([A-Z])/g, "$1-$2").toLowerCase().replaceAll("_", "-");
}

export function displayStatus(value: string, labels: Record<string, string>) {
  return labels[normalizeStatus(value)] ?? value;
}
