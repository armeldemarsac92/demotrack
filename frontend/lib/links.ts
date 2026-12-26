type Query = Record<string, string | string[] | undefined>;

export const textOf = (value: Query[string]) => (typeof value === "string" ? value.trim() : "");

// Les filtres d'un chemin ou d'une liste de liens, tels que l'API les attend.
export function readLimits(query: Query) {
  const year = (key: string) => (/^\d{4}$/.test(textOf(query[key])) ? textOf(query[key]) : "");
  const [since, until] = [year("depuis"), year("jusqua")];
  // Tout décocher n'envoie aucun type : le repère du formulaire le distingue d'une page sans filtre.
  const kinds = [query.type ?? (query.filtre ? "" : [])].flat();
  const filters = [...(since ? [["depuis", since]] : []), ...(until ? [["jusqua", until]] : []), ...kinds.map((kind) => ["type", kind])];
  return { since, until, kinds, filters, page: Math.max(1, Number(textOf(query.page)) || 1) };
}
