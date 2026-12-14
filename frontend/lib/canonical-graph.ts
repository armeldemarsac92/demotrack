import { getApi, type Entity, type Evidence, type Hearing, type Kind, withQuery } from "@/lib/api";
import { normalizeStatus } from "@/lib/format";

export type CanonicalGraphSummary = {
  title: string | null;
  assertionKind?: string;
  hearing?: Hearing;
  observedOn: string | null;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  effectiveFromPrecision: string | null;
  effectiveToPrecision: string | null;
  temporalConflict: boolean;
};

type CanonicalGraph = {
  root: Entity;
  items: {
    edgeId: number;
    from: Entity;
    to: Entity;
    relationshipType: string;
    summary: CanonicalGraphSummary;
  }[];
  next: number | null;
};

type CanonicalGraphProof = {
  source: string;
  revision: number;
  assertionKind: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  license: string;
  locator: string;
  observationKey: string;
  observedOn: string | null;
  otherReferences: string[];
  producer: string;
};

type BodaccNotice = {
  evidenceId: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  recordUrl: string;
  producer: string;
  license: string;
  locator: string;
  collectedAt: string;
  publishedOn: string | null;
  nature: string;
};

type CanonicalGraphEvidence = {
  edgeId: number;
  proof: CanonicalGraphProof;
  corroboratingProofs: { edgeId: number; proof: CanonicalGraphProof }[];
  corporateMandateNotices?: BodaccNotice[];
  next: string | null;
};

export function canonicalCursor(value: string) {
  return /^\d+$/.test(value) && Number.isSafeInteger(Number(value)) ? Number(value) : undefined;
}

export function canonicalEvidenceCursor(value: string) {
  const key = /^(?:proof|notice):([1-9]\d{0,18})$/.exec(value)?.[1];
  return key && BigInt(key) <= 9223372036854775807n ? value : undefined;
}

export function readCanonicalGraph(id: string, filters: { neighborKind?: Kind; from?: string; to?: string; after?: number }) {
  return getApi<CanonicalGraph>(withQuery(
    `/api/canonical/graph/${encodeURIComponent(id)}/neighbors`,
    { view: "summary", limit: 30, ...filters },
  ));
}

export async function readCanonicalGraphEdgeEvidence(rootId: string, edgeId: number, after?: string) {
  const evidence = await getApi<CanonicalGraphEvidence>(withQuery(
    `/api/canonical/graph/edges/${edgeId}/evidence`,
    { rootId, limit: 25, after },
  ));
  if (!evidence) return null;

  return {
    primary: graphEvidence(evidence.edgeId, evidence.proof),
    corroborations: evidence.corroboratingProofs.map(({ edgeId, proof }) => graphEvidence(edgeId, proof)),
    notices: (evidence.corporateMandateNotices ?? []).map(bodaccEvidence),
    next: evidence.next,
  };
}

const assertionNatures: Record<string, string> = {
  "official-record": "administrative",
  "official-decision": "official-act",
  declaration: "declaration",
  assertion: "observation",
};

function graphProofReference(edgeId: number, proof: CanonicalGraphProof) {
  if (!Number.isSafeInteger(edgeId) || edgeId < 1 || !/^[a-z0-9-]{1,64}$/.test(proof.source) ||
      !Number.isSafeInteger(proof.revision) || proof.revision < 1 || !proof.observationKey) return undefined;
  const key = Buffer.from(proof.observationKey, "utf8").toString("base64url");
  if (key.length > 2048) return undefined;
  return `pg1:edge-${edgeId}:${proof.source}:${proof.revision}:${key}`;
}

function graphEvidence(edgeId: number, proof: CanonicalGraphProof): Evidence {
  const reference = graphProofReference(edgeId, proof);
  return {
    id: reference ?? proof.observationKey,
    title: proof.document,
    producer: proof.producer,
    dataset: proof.source,
    externalId: proof.documentKey,
    observationKey: proof.observationKey,
    observedAt: proof.observedOn,
    locator: proof.locator,
    url: proof.documentUrl,
    references: proof.otherReferences,
    version: proof.documentVersion,
    license: proof.license,
    nature: assertionNatures[normalizeStatus(proof.assertionKind)],
    collectedAt: "",
    publicReference: !!reference,
  };
}

function bodaccEvidence(notice: BodaccNotice): Evidence {
  return {
    id: notice.evidenceId,
    title: notice.document,
    producer: notice.producer,
    dataset: "bodacc",
    externalId: notice.documentKey,
    locator: notice.locator,
    url: notice.documentUrl,
    recordUrl: notice.recordUrl,
    license: notice.license,
    nature: notice.nature,
    collectedAt: notice.collectedAt,
    publishedAt: notice.publishedOn,
    publicReference: false,
  };
}
