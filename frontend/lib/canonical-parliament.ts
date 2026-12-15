import { fetchApi, isEntityId, readPage, readParam, withQuery, type Evidence, type Query, type Vote } from "@/lib/api";
import { canonicalCursor } from "@/lib/canonical-graph";
import { readProfileEntity } from "@/lib/profile-reads";

export const voteChambers = { "assemblee-votes": "Assemblée nationale", "senat-votes": "Sénat" };
export type VoteSource = keyof typeof voteChambers;

export function isVoteSource(source: string): source is VoteSource {
  return source === "assemblee-votes" || source === "senat-votes";
}

type ParliamentProof = {
  source: VoteSource;
  revision: number;
  observationKey: string;
  locator: string | null;
  producer: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  documentUpdatedAt: string | null;
  license: string;
  sourceReference: string | null;
};

export type ParliamentBallot = ParliamentProof & {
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

type VotePage = {
  items: ParliamentVote[];
  next: string | null;
  after?: string;
  edition?: string;
  numberedPage?: number;
  restart?: string;
};

export const incompleteVoteLink = "Ce lien de pagination est incomplet.";

export function hasVoteCursor(query: Query) {
  return query.after !== undefined || query.edition !== undefined;
}

export function ballotPath(source: VoteSource, id: string) {
  return `/scrutins/${source}/${encodeURIComponent(id)}`;
}

export function ballotEndpoint(source: VoteSource, id: string) {
  return `/api/canonical/ballots/${source}/${encodeURIComponent(id)}`;
}

export function readVoteProfile(id: string) {
  return readProfileEntity(id, "person", id.startsWith("senat:person:") ? "legacy" : "canonical");
}

export async function readParliamentVotes(endpoint: string, query: Query, byPerson = false): Promise<VotePage | null> {
  const rawAfter = readParam(query, "after");
  const after = byPerson ? canonicalCursor(rawAfter) || undefined : isEntityId(rawAfter) ? rawAfter : undefined;
  const edition = readParam(query, "edition");
  const numberedPage = byPerson && query.page !== undefined ? readPage(query) : undefined;
  if (hasVoteCursor(query) && (!after || !edition || edition.length > 96 || numberedPage !== undefined)) {
    return { items: [], next: null, restart: incompleteVoteLink };
  }
  const response = await fetchApi(withQuery(endpoint, { after, edition, page: numberedPage, limit: 24 }));
  if (response.status === 404) return null;
  if (response.status === 409) {
    return { items: [], next: null, restart: "La publication a changé depuis l’ouverture de cette page." };
  }
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  const page: { items: ParliamentVote[]; next: number | string | null; edition: string } = await response.json();
  return { ...page, next: page.next === null ? null : String(page.next), after: after?.toString(), numberedPage };
}

export function parliamentEvidence(proof: ParliamentProof, ballotLocator?: string): Evidence {
  return {
    id: proof.sourceReference ?? proof.observationKey,
    publicReference: !!proof.sourceReference,
    externalId: proof.documentKey,
    observationKey: proof.observationKey,
    locators: [ballotLocator, proof.locator].filter((value): value is string => !!value),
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

export function canonicalVote(row: ParliamentVote): Vote & { ballotHref: string; chamber: string } {
  return {
    id: row.observationKey,
    number: row.ballotNumber,
    title: row.title,
    date: row.heldOn,
    position: row.position,
    mandateId: row.mandateId,
    byDelegation: row.byDelegation,
    delegatorId: row.delegatorKey,
    sourceStatus: row.sourceStatus,
    positionReasonCode: row.reasonCode,
    sources: [parliamentEvidence(row, row.ballotLocator)],
    chamber: voteChambers[row.source],
    ballotHref: ballotPath(row.source, row.ballotKey),
  };
}
