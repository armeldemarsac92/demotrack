import { fetchApi, isEntityId, readPage, readParam, withQuery, type Evidence, type Query, type Vote } from "@/lib/api";
import { canonicalCursor } from "@/lib/canonical-graph";

export const voteChambers = { "assemblee-votes": "Assemblée nationale", "senat-votes": "Sénat" };
export type VoteSource = keyof typeof voteChambers;

export const amendmentChambers = { "assemblee-amendments": "Assemblée nationale", "senat-amendments": "Sénat" };
type AmendmentSource = keyof typeof amendmentChambers;

export function isVoteSource(source: string): source is VoteSource {
  return source === "assemblee-votes" || source === "senat-votes";
}

type ParliamentProof = {
  source: string;
  revision: number;
  observationKey: string;
  locator: string | null;
  producer: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  documentUpdatedAt?: string | null;
  license: string;
  sourceReference: string | null;
};

export type ParliamentBallot = ParliamentProof & {
  source: VoteSource;
  ballotNumber: string;
  title: string;
  heldOn: string | null;
  result: string;
  resultBasis: string;
};

type ParliamentVote = ParliamentBallot & {
  ballotKey: string;
  ballotLocator: string;
  actorKey: string;
  personId: string | null;
  personName: string | null;
  position: string;
  mandateId: string | null;
  byDelegation: boolean | null;
  delegatorKey: string | null;
  sourceStatus: string | null;
  reasonCode: string | null;
};

type ParliamentAmendment = ParliamentProof & {
  source: AmendmentSource;
  publicationScope: string;
  amendmentNumber: string;
  textKey: string;
  filedOn: string;
  result: string | null;
  recordUrl: string;
  role: string | null;
  authorEvidenceKey: string | null;
  authorLocator: string | null;
  providerRank: number | null;
};

type ParliamentCollaboration = ParliamentProof & {
  personName: string;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  observedOn: string | null;
};

type ParliamentPage<Row> = {
  items: Row[];
  next: string | null;
  after?: string;
  edition?: string;
  numberedPage?: number;
  restart?: string;
};

export const incompleteParliamentLink = "Ce lien de pagination est incomplet.";

export function hasParliamentCursor(query: Query) {
  return query.after !== undefined || query.edition !== undefined;
}

export function ballotPath(source: VoteSource, id: string) {
  return `/scrutins/${source}/${encodeURIComponent(id)}`;
}

export function ballotEndpoint(source: VoteSource, id: string) {
  return `/api/canonical/ballots/${source}/${encodeURIComponent(id)}`;
}

export async function readParliamentVotes(endpoint: string, query: Query, byPerson = false) {
  const rawAfter = readParam(query, "after");
  const after = byPerson ? canonicalCursor(rawAfter) || undefined : isEntityId(rawAfter) ? rawAfter : undefined;
  const edition = readParam(query, "edition");
  const numberedPage = byPerson && query.page !== undefined ? readPage(query) : undefined;
  if (hasParliamentCursor(query) && (!after || !edition || edition.length > 96 || numberedPage !== undefined)) {
    return incompleteParliamentPage<ParliamentVote>();
  }
  return readParliamentPage<ParliamentVote>(endpoint, { after, edition, page: numberedPage });
}

export function readAmendmentFilters(query: Query) {
  const source = readParam(query, "source");
  const year = readParam(query, "year").trim();
  const text = readParam(query, "text").trim();
  return {
    source: source === "assemblee-amendments" || source === "senat-amendments" ? source : undefined,
    year: /^[0-9]{1,4}$/.test(year) && Number(year) > 0 ? year : undefined,
    text: text && text.length <= 512 && !text.includes("\0") ? text : undefined,
  };
}

function evidenceIdCursor(value: string) {
  return /^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n ? value : undefined;
}

export async function readParliamentAmendments(id: string, query: Query) {
  const after = evidenceIdCursor(readParam(query, "after"));
  const edition = readParam(query, "edition");
  const page = query.page !== undefined ? readPage(query) : undefined;
  if (hasParliamentCursor(query) && (!after || !/^[0-9a-f]{32}$/i.test(edition) || page !== undefined)) {
    return incompleteParliamentPage<ParliamentAmendment>();
  }
  return readParliamentPage<ParliamentAmendment>(`/api/canonical/entities/${encodeURIComponent(id)}/amendments`, {
    ...readAmendmentFilters(query), after, edition, page,
  });
}

export async function readParliamentCollaborations(id: string, query: Query) {
  const after = evidenceIdCursor(readParam(query, "after"));
  const page = query.page !== undefined ? readPage(query) : undefined;
  if (hasParliamentCursor(query) && (!after || query.edition !== undefined || page !== undefined)) {
    return incompleteParliamentPage<ParliamentCollaboration>();
  }
  return readParliamentPage<ParliamentCollaboration>(`/api/canonical/entities/${encodeURIComponent(id)}/collaborations`, {
    after, page,
  });
}

function incompleteParliamentPage<Row>(): ParliamentPage<Row> {
  return { items: [], next: null, restart: incompleteParliamentLink };
}

async function readParliamentPage<Row>(
  endpoint: string,
  query: Record<string, string | number | undefined> & { page?: number },
): Promise<ParliamentPage<Row> | null> {
  const response = await fetchApi(withQuery(endpoint, { ...query, limit: 24 }));
  if (response.status === 404) return null;
  if (response.status === 409) {
    return { items: [], next: null, restart: "La publication a changé depuis l’ouverture de cette page." };
  }
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  const page: { items: Row[]; next: number | string | null; edition?: string } = await response.json();
  return { ...page, next: page.next === null ? null : String(page.next), after: query.after?.toString(), numberedPage: query.page };
}

export function parliamentEvidence(proof: ParliamentProof, parentLocator?: string | null): Evidence {
  return {
    id: proof.sourceReference ?? proof.observationKey,
    publicReference: !!proof.sourceReference,
    externalId: proof.documentKey,
    observationKey: proof.observationKey,
    locators: [parentLocator, proof.locator].filter((value): value is string => !!value),
    title: proof.document,
    producer: proof.producer,
    dataset: proof.source,
    url: proof.documentUrl,
    updatedAt: proof.documentUpdatedAt,
    version: proof.documentVersion,
    revision: proof.revision,
    license: proof.license,
    nature: "parliamentary-record",
    collectedAt: "",
  };
}

export function amendmentEvidence(row: ParliamentAmendment): Evidence {
  return {
    ...parliamentEvidence({
      ...row,
      observationKey: row.authorEvidenceKey ?? row.observationKey,
      locator: row.authorEvidenceKey ? row.authorLocator : row.locator,
    }, row.authorEvidenceKey ? row.locator : undefined),
    recordUrl: row.recordUrl,
  };
}

export function canonicalVote(row: ParliamentVote): Vote & { ballotHref: string; chamber: string } {
  return {
    id: row.observationKey,
    number: row.ballotNumber,
    title: row.title,
    date: row.heldOn,
    position: row.position,
    mandateId: row.mandateId,
    byDelegation: row.byDelegation,
    delegatorId: row.delegatorKey?.replace(/^senat:person:/, "") ?? null,
    sourceStatus: row.sourceStatus,
    positionReasonCode: row.reasonCode,
    sources: [parliamentEvidence(row, row.ballotLocator)],
    chamber: voteChambers[row.source],
    ballotHref: ballotPath(row.source, row.ballotKey),
  };
}
