import { MAX_SEARCH_LENGTH, readApi, withQuery, type Entity } from "@/lib/api";
import { isCanonicalEntityId, type CanonicalPosition, type CanonicalSource } from "@/lib/canonical-graph";

type SharedEmployerResults = {
  items: {
    id: string;
    employer: Entity & { siren?: string | null };
    personCount: number;
    positions: {
      position: CanonicalPosition;
      person: Entity;
      corroboration: CanonicalSource[];
      relationType: string;
    }[];
    positionsNext: number | null;
  }[];
  next: string | null;
};

export const SHARED_EMPLOYERS_API_PATH = "/api/canonical/shared-employers";
export const SHARED_EMPLOYERS_PAGE_SIZE = 24;
export const SHARED_EMPLOYERS_TIMEOUT_MS = 30_000;
export const sharedEmployerSearchError = `Saisissez entre 2 et ${MAX_SEARCH_LENGTH} caractères ou laissez le champ vide.`;

export function isSharedEmployerSearchTerm(q: string) {
  return q.length === 0 || (q.length >= 2 && q.length <= MAX_SEARCH_LENGTH && /[\p{L}\p{N}]/u.test(q));
}

type EmployerPageQuery = { after?: string; employer?: string; positionAfter?: string };

export function sharedEmployerPagination(after?: string, employer?: string, positionAfter?: string): EmployerPageQuery | null {
  if ((after && (!isCanonicalEntityId(after) || employer)) || (employer && !isCanonicalEntityId(employer))
      || (positionAfter && (!employer || !/^\d{1,10}$/.test(positionAfter) || Number(positionAfter) > 2_147_483_647))) return null;
  return { after, employer, positionAfter };
}

export function readSharedEmployers(q: string, pagination: EmployerPageQuery) {
  const path = withQuery(SHARED_EMPLOYERS_API_PATH, { q, ...pagination, limit: SHARED_EMPLOYERS_PAGE_SIZE });
  return readApi<SharedEmployerResults>(path, SHARED_EMPLOYERS_TIMEOUT_MS);
}
