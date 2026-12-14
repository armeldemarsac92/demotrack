import { getApi, isCanonicalEntityId, isEntityId, withQuery, type Entity, type Evidence, type Kind } from "@/lib/api";
import { legacyProfileEndpoint } from "@/lib/profile-reads";
import { readSourceSegment } from "@/lib/source-evidence";

type MatchedFact = {
  evidenceId: number;
  label: string;
  source: string;
  revision: number;
  assertionKind: string;
  observationKey: string;
  locator: string | null;
  observedOn: string | null;
  otherReferences: string[] | null;
  producer: string;
  document: string;
  documentUrl: string;
  documentKey: string;
  documentVersion: string;
  documentSha256: string;
  license: string;
  publishedOn: string | null;
  collectedAt: string;
  recordUrl?: string | null;
  sourceReference?: string | null;
};

type CanonicalSearchResult = {
  items: (Entity & { positions: []; matchedFacts: MatchedFact[] })[];
  next: string | null;
};

export function readCanonicalSearch(criteria: { q: string; kind?: Kind; source?: string }, after?: string, page?: number) {
  return getApi<CanonicalSearchResult>(withQuery("/api/canonical/search", { ...criteria, limit: 24, after, page }));
}

export function invalidSelection(after: string | null, organizationId: string | null, career?: string) {
  return (after !== null && !isCanonicalEntityId(after)) ||
    (organizationId !== null && (!career || !/^[a-z0-9:_ -]{1,200}$/i.test(organizationId)));
}

export async function readSearchOrganization(identity: string) {
  const organization = await getApi<Entity>(withQuery("/api/canonical/search/organization", { identity }));
  return organization ?? (isEntityId(identity) ? getApi<Entity>(legacyProfileEndpoint(identity, "organization")) : null);
}

const assertionNatures: Record<string, string> = {
  official_record: "administrative", official_decision: "official-act", assertion: "observation",
};

export function searchEvidence(fact: MatchedFact): Evidence {
  const reference = fact.sourceReference?.startsWith("pg1:") ? readSourceSegment(fact.sourceReference)?.id : undefined;
  return {
    id: reference ?? String(fact.evidenceId),
    publicReference: !!reference,
    title: fact.document,
    producer: fact.producer,
    dataset: fact.source,
    externalId: fact.documentKey,
    observationKey: fact.observationKey,
    locator: fact.locator,
    observedAt: fact.observedOn,
    publishedAt: fact.publishedOn,
    recordUrl: fact.recordUrl,
    references: fact.recordUrl ? [] : fact.otherReferences,
    url: fact.documentUrl,
    version: fact.documentVersion,
    license: fact.license,
    nature: assertionNatures[fact.assertionKind] ?? fact.assertionKind,
    collectedAt: fact.collectedAt,
  };
}
