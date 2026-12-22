import { getApi, isCanonicalEntityId, MAX_PAGE, readApi, readPage, readParam, withQuery, type Entity, type Kind, type Paged, type Query } from "@/lib/api";

export type DirectoryView = "roots" | "all" | "canonical";

export type NameWitness = {
  name: string;
  source: string;
  sourceReference: string;
};

export type NameMatch = {
  id: string;
  name: string;
  source: string;
  sourceReference: string | null;
  matchKind: "normalized" | "inverted" | "joined" | "additional" | "edit";
  targetWitness?: NameWitness | null;
  ownerWitness?: NameWitness | null;
};

export type NameMatches = { items: NameMatch[]; overflow: boolean };

export type DirectoryEntity = Entity & {
  source?: string;
  nameMatches?: NameMatches | null;
};

type DirectoryPage = { items: DirectoryEntity[]; next: string | null };
type DirectoryPagination = { after?: string; page?: never } | { after?: never; page?: number };

export function directoryCursor(value: string, scope: DirectoryView | "person") {
  const [cursorScope, id, name, extra] = value.split("/");
  return cursorScope === scope && id && isCanonicalEntityId(id) && name !== undefined && !name.includes("\0")
    && extra === undefined ? value : undefined;
}

export function readCanonicalDirectory(kind: Kind, view?: DirectoryView, limit = 24, pagination: DirectoryPagination = {}) {
  return getApi<DirectoryPage>(withQuery("/api/canonical/directory", { kind, view, limit, ...pagination }));
}

export function readCanonicalNameMatches(id: string) {
  return getApi<NameMatches>(`/api/canonical/entities/${encodeURIComponent(id)}/name-matches`);
}

export function readDirectoryPagination(query: Query, scope: DirectoryView | "person") {
  const rawCursor = readParam(query, "after");
  const after = directoryCursor(rawCursor, scope);
  const page = !rawCursor && readParam(query, "page") ? readPage(query) : undefined;
  const position = Number(readParam(query, "position"));
  const validPosition = Number.isSafeInteger(position) && position > 1 && position <= MAX_PAGE;
  const cursorPage = after ? (validPosition ? position : undefined) : 1;
  return { after, page, cursorPage };
}

export async function readDirectoryWithLegacy(scope: DirectoryView | "person", after?: string, page?: number) {
  const pageSize = 24;
  const kind = scope === "person" ? "person" : "organization";
  const view = scope === "person" ? undefined : scope;
  const result = await readCanonicalDirectory(kind, view, pageSize, after ? { after } : { page });
  if (result !== null) {
    return { ...result, numbered: page === undefined ? null : { page, hasMore: result.next !== null } };
  }
  if (scope === "canonical") return null;
  const legacy = await readApi<Paged<Entity>>(withQuery(kind === "person" ? "/api/persons" : "/api/organizations", {
    page: page ?? 1, pageSize, roots: view === "roots" ? "true" : undefined, source: view ? "dila" : undefined,
  }));
  return { items: legacy.items, next: null, numbered: legacy };
}
