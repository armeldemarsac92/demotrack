import { getApi, isCanonicalEntityId, withQuery, type Entity, type Kind } from "@/lib/api";

export type DirectoryView = "roots" | "all";

type DirectoryPage = { items: Entity[]; next: string | null };
type DirectoryPagination = { after?: string; page?: never } | { after?: never; page?: number };

export function directoryCursor(value: string, scope: DirectoryView | "person") {
  const [cursorScope, id, name, extra] = value.split("/");
  return cursorScope === scope && id && isCanonicalEntityId(id) && name !== undefined && !name.includes("\0")
    && extra === undefined ? value : undefined;
}

export function readCanonicalDirectory(kind: Kind, view?: DirectoryView, limit = 24, pagination: DirectoryPagination = {}) {
  return getApi<DirectoryPage>(withQuery("/api/canonical/directory", { kind, view, limit, ...pagination }));
}
