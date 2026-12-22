import { MAX_PAGE, MAX_SEARCH_LENGTH, isCanonicalEntityId, readApi, withQuery, type Entity, type Evidence, type Query } from "@/lib/api";
import { canonicalEvidence, type CanonicalFact } from "@/lib/source-evidence";

export type SharedEmployerEvidenceRole = "employment" | "responsibility" | "employer" | "identity";

type SharedEmployerProof = CanonicalFact & { documentSha256: string };

type SharedEmployerResults = {
  items: {
    id: string;
    employer: Entity & { siren?: string | null };
    personCount: number;
    positions: {
      position: SharedEmployerProof & {
        title: string;
        effectiveFrom: string | null;
        effectiveFromPrecision: Evidence["positionStartPrecision"];
        effectiveFromRaw: string | null;
        effectiveTo: string | null;
        effectiveToPrecision: Evidence["positionEndPrecision"];
        effectiveToRaw: string | null;
        temporalConflict: boolean;
        declaredRetained: boolean | null;
      };
      person: Entity;
      corroboration: (SharedEmployerProof & { evidenceRole: SharedEmployerEvidenceRole })[];
      relationType: string;
    }[];
    positionsNext: number | null;
  }[];
  next: string | null;
};

export const SHARED_EMPLOYERS_API_PATH = "/api/canonical/shared-employers";
export const SHARED_EMPLOYERS_PAGE_SIZE = 24;
export const SHARED_EMPLOYERS_TIMEOUT_MS = 30_000;
export const sharedEmployerSearchError = `Saisissez entre 2 et ${MAX_SEARCH_LENGTH} caractères, dont au moins une lettre ou un chiffre, ou laissez le champ vide.`;

export function isSharedEmployerSearchTerm(q: string) {
  return q.length === 0 || (q.length >= 2 && q.length <= MAX_SEARCH_LENGTH && /[\p{L}\p{Nd}]/u.test(q.normalize("NFD")) && !/\p{Cc}/u.test(q));
}

type EmployerPageQuery = { page?: number; after?: string; employer?: string; positionAfter?: string };

export function sharedEmployerPagination(query: Query | URLSearchParams): EmployerPageQuery | null {
  const read = (key: string) => {
    if (!(query instanceof URLSearchParams)) return query[key];
    const values = query.getAll(key);
    return values.length > 1 ? values : values[0];
  };
  const page = read("page");
  const after = read("after");
  const employer = read("employer");
  const positionAfter = read("positionAfter");
  if (page !== undefined && (typeof page !== "string" || !/^\d+$/.test(page) || Number(page) < 1 || Number(page) > MAX_PAGE
      || after !== undefined || employer !== undefined)) return null;
  if (after !== undefined && (typeof after !== "string" || !isCanonicalEntityId(after) || employer !== undefined)) return null;
  if (employer !== undefined && (typeof employer !== "string" || !isCanonicalEntityId(employer))) return null;
  if (positionAfter !== undefined && (typeof positionAfter !== "string" || !employer
      || !/^\d{1,10}$/.test(positionAfter) || Number(positionAfter) > 2_147_483_647)) return null;
  return { page: page === undefined ? undefined : Number(page), after, employer, positionAfter };
}

export function sharedEmployerEvidence(proof: SharedEmployerProof): Evidence {
  return { ...canonicalEvidence(proof), sha256: proof.documentSha256, revision: proof.revision ?? undefined };
}

export function readSharedEmployers(q: string, pagination: EmployerPageQuery) {
  const path = withQuery(SHARED_EMPLOYERS_API_PATH, { q, ...pagination, limit: SHARED_EMPLOYERS_PAGE_SIZE });
  return readApi<SharedEmployerResults>(path, SHARED_EMPLOYERS_TIMEOUT_MS);
}
