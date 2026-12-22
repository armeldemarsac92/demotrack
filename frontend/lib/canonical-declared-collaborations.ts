import { DECLARED_COLLABORATIONS_TIMEOUT_MS, MAX_SEARCH_LENGTH, getApi, withQuery, type Entity, type Evidence, type Paged, type Position } from "@/lib/api";
import { canonicalEvidence, type CanonicalFact } from "@/lib/source-evidence";

type DeclaredCollaboration = {
  id: number;
  title: string;
  chamber: string;
  startedOn: string | null;
  startedPrecision: Evidence["declaredStartDatePrecision"];
  endedOn: string | null;
  endedPrecision: Evidence["declaredEndDatePrecision"];
  employee: Entity;
  employer: Entity;
  evidence: CanonicalFact[];
  declarationUrl: string | null;
  filedAt: string | null;
  declarationKey: string;
  declarationVersion: string;
};

type DeclaredCollaborationRow = Omit<DeclaredCollaboration, "id" | "chamber" | "declarationUrl" | "filedAt" | "declarationKey" | "declarationVersion" | "employee" | "employer" | "evidence"> & {
  id: string | number;
  chamber?: string;
  employee?: Entity | null;
  employer?: Entity | null;
  observedAt?: string | null;
  sources: Evidence[];
};

export type DeclaredCollaborationsPage = {
  items: DeclaredCollaborationRow[];
  next: string | null;
  numbered?: Pick<Paged<unknown>, "page" | "hasMore">;
};

export function isDeclaredCollaborationTerm(term: string) {
  return term.length >= 2 && term.length <= MAX_SEARCH_LENGTH && !term.includes("\0") &&
    /[\p{L}\p{Nd}].*[\p{L}\p{Nd}]/su.test(term);
}

export function declaredCollaborationCursor(after: string) {
  return /^[1-9]\d{0,18}$/.test(after) && BigInt(after) <= 9223372036854775807n ? after : undefined;
}

async function readCanonicalPage(endpoint: string, filters: { q?: string; after?: string }): Promise<DeclaredCollaborationsPage | null> {
  const page = await getApi<{ items: DeclaredCollaboration[]; next: number | null }>(
    withQuery(endpoint, filters), DECLARED_COLLABORATIONS_TIMEOUT_MS,
  );
  return page && {
    items: page.items.map(({ evidence, declarationUrl, filedAt, declarationKey, declarationVersion, ...item }) => ({
      ...item,
      sources: evidence.map((proof) => proof.assertionKind === "declaration"
        ? canonicalEvidence({ ...proof, recordUrl: declarationUrl, filedAt, declarationKey, declarationVersion })
        : { ...canonicalEvidence(proof), nature: "parliamentary-record" }),
    })),
    next: page.next === null ? null : String(page.next),
  };
}

export async function searchDeclaredCollaborations(q: string, after?: string) {
  const page = await readCanonicalPage("/api/canonical/declared-collaborations", { q, after });
  if (page || after) return page;
  return readNumberedDeclaredCollaborations("/api/collaborations", { q, mode: "declared", page: 1 });
}

export function readDeclaredCollaborations(id: string, after?: string) {
  return readCanonicalPage(`/api/canonical/entities/${encodeURIComponent(id)}/declared-collaborations`, { after });
}

export async function readNumberedDeclaredCollaborations(endpoint: string, filters: { q?: string; mode?: "declared"; page: number }): Promise<DeclaredCollaborationsPage | null> {
  const page = await getApi<Paged<Position>>(
    withQuery(endpoint, { ...filters, pageSize: 24 }), DECLARED_COLLABORATIONS_TIMEOUT_MS,
  );
  return page && {
    items: page.items.map((row) => {
      const activity = row.sources.find((proof) => proof.declaredStartDatePrecision);
      return {
        id: row.id,
        title: row.title,
        employee: row.person,
        employer: row.employer,
        sources: row.sources,
        observedAt: row.observedAt,
        startedOn: row.startDate ?? null,
        startedPrecision: activity?.declaredStartDatePrecision,
        endedOn: row.endDate ?? null,
        endedPrecision: activity?.declaredEndDatePrecision,
      };
    }),
    next: null,
    numbered: { page: page.page, hasMore: page.hasMore },
  };
}
