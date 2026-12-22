import { MAX_PAGE, MAX_SEARCH_LENGTH, isCanonicalEntityId, getApi, readApi, withQuery,
  type Entity, type Evidence, type Paged, type Position, type Query } from "@/lib/api";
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

type Employment = Omit<Position, "status"> & {
  relationType?: string;
  corroboration?: (Evidence & { evidenceRole: SharedEmployerEvidenceRole })[];
};

type EmployerGroup = {
  id: string;
  employer: Omit<Entity, "id"> & { id?: string | null; siren?: string | null };
  personCount: number;
  positions: Employment[];
  positionsNext?: number | null;
};

type EmployerPage = {
  items: EmployerGroup[];
  next: string | null;
  numbered?: Pick<Paged<unknown>, "page" | "hasMore">;
};

function evidence(proof: SharedEmployerProof): Evidence {
  return { ...canonicalEvidence(proof), sha256: proof.documentSha256, revision: proof.revision ?? undefined };
}

function employment({ position, person, corroboration, relationType }: SharedEmployerResults["items"][number]["positions"][number]): Employment {
  const { evidenceId, title, effectiveFrom, effectiveFromPrecision, effectiveFromRaw, effectiveTo,
    effectiveToPrecision, effectiveToRaw, observedOn, temporalConflict, declaredRetained } = position;
  return {
    id: String(evidenceId), title, person, relationType, observedAt: observedOn, dateConflict: temporalConflict,
    startDate: effectiveFrom, startPrecision: effectiveFromPrecision, startDateRaw: effectiveFromRaw,
    endDate: effectiveTo, endPrecision: effectiveToPrecision, endDateRaw: effectiveToRaw,
    sources: [{
      ...evidence(position), positionTitle: title, positionStartDate: effectiveFrom, positionStartRaw: effectiveFromRaw,
      positionStartPrecision: effectiveFromPrecision, positionEndDate: effectiveTo, positionEndRaw: effectiveToRaw,
      positionEndPrecision: effectiveToPrecision, positionDateConflict: temporalConflict, declaredRetained,
    }],
    corroboration: corroboration.map(proof => ({ ...evidence(proof), evidenceRole: proof.evidenceRole })),
  };
}

export async function readSharedEmployers(q: string, pagination: EmployerPageQuery): Promise<EmployerPage> {
  const path = withQuery(SHARED_EMPLOYERS_API_PATH, { q, ...pagination, limit: SHARED_EMPLOYERS_PAGE_SIZE });
  const result = await getApi<SharedEmployerResults>(path, SHARED_EMPLOYERS_TIMEOUT_MS);
  if (result) {
    return {
      items: result.items.map(group => ({ ...group, positions: group.positions.map(employment) })),
      next: result.next,
    };
  }

  // A numbered list cannot reproduce either canonical cursor or a selected employer.
  if (pagination.after || pagination.employer) throw new Error("Page d’employeurs indisponible");
  const page = await readApi<Paged<EmployerGroup>>(withQuery("/api/shared-employers", {
    q, page: pagination.page ?? 1, pageSize: SHARED_EMPLOYERS_PAGE_SIZE,
  }), SHARED_EMPLOYERS_TIMEOUT_MS);
  return { items: page.items, next: null, numbered: { page: page.page, hasMore: page.hasMore } };
}
