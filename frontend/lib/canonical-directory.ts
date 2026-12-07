import { type Entity, type Kind, withQuery, getApi } from "@/lib/api";
import { isCanonicalEntityId } from "@/lib/canonical-graph";

export type DirectoryView = "roots" | "all";

type DirectoryPage = { items: Entity[]; next: string | null };

export function directoryCursor(value: string, scope: DirectoryView | "person") {
  const [cursorScope, id, name, extra] = value.split("/");
  return cursorScope === scope && id && isCanonicalEntityId(id) && name !== undefined && !name.includes("\0")
    && extra === undefined ? value : undefined;
}

export async function readCanonicalDirectory(kind: Kind, view?: DirectoryView, after?: string, limit?: number) {
  const result = await getApi<DirectoryPage>(withQuery("/api/canonical/directory", { kind, view, after, limit }));
  if (result === null) throw new Error("Annuaire canonique indisponible");
  return result;
}
