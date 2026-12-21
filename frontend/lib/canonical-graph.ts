import { getApi, type BodaccNotice, type Decision, type Entity, type Evidence, type Hearing, type Kind, type PositionPeriods, withQuery } from "@/lib/api";
import { normalizeStatus } from "@/lib/format";
import { canonicalEvidence, type CanonicalFact } from "@/lib/source-evidence";

export type CanonicalGraphSummary = {
  title: string | null;
  assertionKind?: string;
  hearing?: Hearing | null;
  affiliationRole?: string | null;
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

type CanonicalGraphProof = PositionPeriods & {
  correctionHistory?: Evidence["correctionHistory"];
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

type CanonicalGraphEvidence = {
  edgeId: number;
  proof: CanonicalGraphProof;
  corroboratingProofs: { edgeId: number; proof: CanonicalGraphProof }[];
  corporateMandateNotices?: BodaccNotice[];
  next: string | null;
};

type CanonicalDecision = CanonicalFact & {
  supplements?: CanonicalDecision[];
  decisionKind: string;
  title: string;
  extractedRoleTitle?: string | null;
  excerpt: string | null;
  contextExcerpt: string | null;
  contextLocator: string | null;
  publishedOn: string | null;
  signedOn: string | null;
  effectiveOn: string | null;
  silentActArticles?: string[] | null;
  timingEvidence?: Decision["timingEvidence"];
  sourceReference: string;
  nor: string | null;
  governmentRole: string | null;
};

export function readCanonicalDecisions(id: string, after?: number, limit = 24) {
  return getApi<{ items: CanonicalDecision[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/decisions`,
    { after, limit },
  ));
}

export function canonicalDecision(decision: CanonicalDecision): Decision {
  return {
    id: String(decision.evidenceId),
    kind: decision.decisionKind,
    title: decision.title,
    nor: decision.nor,
    governmentRole: decision.governmentRole,
    extractedRoleTitle: decision.extractedRoleTitle,
    excerpt: decision.excerpt,
    contextExcerpt: decision.contextExcerpt,
    publishedAt: decision.publishedOn,
    signedAt: decision.signedOn,
    effectiveAt: decision.effectiveOn,
    silentActArticles: decision.silentActArticles,
    timingEvidence: decision.timingEvidence,
    sources: [decision, ...(decision.supplements ?? [])].map(proof => ({
      ...canonicalEvidence(proof),
      references: proof.otherReferences,
      locators: proof.contextLocator && proof.contextLocator !== proof.locator
        ? [proof.contextLocator, proof.locator].filter((locator): locator is string => !!locator)
        : undefined,
    })),
  };
}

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
  if (!Number.isSafeInteger(edgeId) || edgeId < 1 || !/^[A-Za-z0-9_-]{1,64}$/.test(proof.source) ||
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
    mandatePeriod: proof.mandatePeriod,
    functionPeriod: proof.functionPeriod,
    correctionHistory: proof.correctionHistory,
    url: proof.documentUrl,
    references: proof.otherReferences,
    version: proof.documentVersion,
    license: proof.license,
    nature: assertionNatures[normalizeStatus(proof.assertionKind)],
    collectedAt: "",
    publicReference: !!reference,
  };
}

export function bodaccEvidence(notice: BodaccNotice): Evidence {
  return {
    id: notice.evidenceId,
    title: notice.document,
    producer: notice.producer,
    dataset: "bodacc",
    externalId: notice.documentKey,
    locator: notice.locator,
    url: notice.documentUrl,
    sha256: notice.documentSha256,
    recordUrl: notice.recordUrl,
    license: notice.license,
    nature: notice.nature,
    collectedAt: notice.collectedAt,
    publishedAt: notice.publishedOn,
    publicReference: false,
  };
}
