import { fetchApi, readParam, type Evidence, type Query, withQuery } from "@/lib/api";
import { canonicalCursor, readCanonicalEntity } from "@/lib/canonical-graph";

type ParliamentProof = {
  source: string;
  observationKey: string;
  locator: string | null;
  producer: string;
  document: string;
  documentUrl: string;
  documentVersion: string;
  documentUpdatedAt?: string | null;
  license: string;
};

type ParliamentRows = {
  votes: ParliamentProof & {
    ballotNumber: string;
    ballotLocator: string;
    title: string;
    heldOn: string | null;
    position: string;
    byDelegation: boolean | null;
    delegatorKey: string | null;
    sourceStatus: string | null;
    reasonCode: string | null;
  };
  amendments: ParliamentProof & {
    amendmentNumber: string;
    textKey: string;
    filedOn: string;
    result: string | null;
    recordUrl: string;
    role: string | null;
    authorEvidenceKey: string | null;
    authorLocator: string | null;
  };
  collaborations: ParliamentProof & {
    personName: string;
    effectiveFrom: string | null;
    effectiveTo: string | null;
    observedOn: string | null;
  };
};

type ParliamentPage<T> = { items: T[]; next: number | null; edition?: string };

export async function readCanonicalParliament<K extends keyof ParliamentRows>(id: string, view: K, query: Query) {
  const rawAfter = readParam(query, "after");
  const after = canonicalCursor(rawAfter);
  const edition = readParam(query, "edition");
  const versioned = view !== "collaborations";
  const validEdition = view === "amendments"
    ? /^[\da-f]{32}$/i.test(edition)
    : edition.length > 0 && edition.length <= 96;
  const paginated = query.after !== undefined || query.edition !== undefined;
  const incomplete = paginated && (!after || Number(after) < 1 || (versioned && !validEdition));
  const resource = withQuery(`/api/canonical/entities/${encodeURIComponent(id)}/${view}`, {
    after,
    edition: versioned && after ? edition : undefined,
    limit: 24,
  });
  const [person, response] = await Promise.all([
    readCanonicalEntity(id),
    incomplete ? null : fetchApi(resource),
  ]);
  if (!person || person.kind !== "person" || response?.status === 404) return null;
  if (incomplete || response?.status === 409) {
    return {
      person,
      items: [],
      restart: incomplete ? "Ce lien de pagination est incomplet." : "La publication a changé depuis l’ouverture de cette page.",
      after,
      next: undefined,
    };
  }
  if (!response?.ok) throw new Error(`Réponse API ${response?.status}`);
  const page: ParliamentPage<ParliamentRows[K]> = await response.json();
  return {
    person,
    items: page.items,
    restart: undefined,
    after,
    next: page.next === null ? undefined : { after: page.next, edition: page.edition },
  };
}

export function parliamentEvidence(
  proof: ParliamentProof,
  options?: { observationKey?: string | null; additionalLocator?: string | null; recordUrl?: string },
): Evidence {
  const locators = [...new Set([options?.additionalLocator, proof.locator].filter((value): value is string => !!value))];
  const observationKey = options?.observationKey ?? proof.observationKey;
  return {
    id: observationKey,
    externalId: observationKey,
    locator: locators[0],
    locators,
    title: proof.document,
    producer: proof.producer,
    dataset: proof.source,
    url: proof.documentUrl,
    recordUrl: options?.recordUrl,
    updatedAt: proof.documentUpdatedAt,
    version: proof.documentVersion,
    license: proof.license,
    nature: "parliamentary-record",
    collectedAt: "",
    publicReference: false,
  };
}
