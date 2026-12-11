import { MAX_SEARCH_LENGTH, type Entity, withQuery, getApi } from "@/lib/api";
import { type CanonicalSource } from "@/lib/canonical-graph";

export type DeclaredCollaboration = {
  id: number;
  title: string;
  startedOn: string | null;
  endedOn: string | null;
  employee: Entity;
  employer: Entity;
  evidence: CanonicalSource[];
};

type DeclaredCollaborationsPage = { items: DeclaredCollaboration[]; next: number | null };

export function isDeclaredCollaborationTerm(term: string) {
  return term.length >= 2 && term.length <= MAX_SEARCH_LENGTH && /[\p{L}\p{N}].*[\p{L}\p{N}]/su.test(term);
}

export function searchDeclaredCollaborations(q: string, after?: string) {
  return getApi<DeclaredCollaborationsPage>(withQuery("/api/canonical/declared-collaborations", { q, after }));
}

export function readDeclaredCollaborations(id: string, after?: string) {
  return getApi<DeclaredCollaborationsPage>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/declared-collaborations`, { after },
  ));
}
