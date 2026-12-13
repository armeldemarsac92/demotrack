import { cache } from "react";
import { getApi, type Decision, type Entity, type Evidence, type Kind, type Position, withQuery } from "@/lib/api";
import { normalizeStatus } from "@/lib/format";

export type CanonicalSource = {
  assertionKind: string;
  document: string;
  documentUrl: string;
  documentVersion: string;
  license: string;
  locator: string;
  observationKey: string;
  otherReferences: string[];
  producer: string;
  publicReferenceId?: string;
  source: string;
};

type CanonicalGraphSummary = {
  title: string | null;
  observedOn: string | null;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  effectiveFromPrecision: string | null;
  effectiveToPrecision: string | null;
  temporalConflict: boolean;
};

type CanonicalGraphProof = CanonicalSource & CanonicalGraphSummary & { revision: number };

type CanonicalGraphEdge = {
  edgeId: number;
  from: Entity;
  to: Entity;
  relationshipType: string;
  summary: CanonicalGraphSummary;
};

type CanonicalGraphEdgeEvidence = {
  edgeId: number;
  proof: CanonicalGraphProof;
  corroboratingProofs: { edgeId: number; proof: CanonicalGraphProof }[];
  corporateMandateNotices?: BodaccNotice[];
  next: string | null;
};

type CanonicalGraph = {
  root: Entity;
  items: CanonicalGraphEdge[];
  next: number | null;
  truncated: boolean;
};

export type CanonicalEntity = Entity & CanonicalSource & {
  evidenceKind: string | null;
  identityState: "source_identity" | "corroborated" | "provisional";
  revision: number;
};

export type PublicDocumentaryEvidence = Evidence & {
  observationKey?: string;
  observedAt?: string | null;
};

type CanonicalDecision = CanonicalSource & {
  evidenceId: number;
  revision: number;
  decisionKind: string;
  title: string;
  extractedRoleTitle?: string | null;
  excerpt: string | null;
  contextExcerpt: string | null;
  contextLocator: string | null;
  publishedOn: string | null;
  signedOn: string | null;
  effectiveOn: string | null;
};

type BodaccNoticeDocument = {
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

type BodaccNotice = BodaccNoticeDocument & { evidenceId: string };

type PositionFactEvidence = (CanonicalSource & {
  revision: number;
  kind: "appointment";
  effectiveOn: string;
}) | (CanonicalSource & {
  revision: number;
  kind: "corroborating_position";
  collectedAt: string;
  observedOn?: string | null;
  publishedOn?: string | null;
}) | (CanonicalSource & {
  revision: number;
  kind: "corporate_registry";
  collectedAt: string;
  publishedOn?: string | null;
}) | (BodaccNoticeDocument & {
  assertionKind: "official_decision" | "official_record";
  documentVersion: string;
  effectiveOn: null;
  kind: "corporate_mandate";
  observationKey: null;
  otherReferences: string[];
  revision: number;
  source: "bodacc";
});

export type CanonicalPosition = CanonicalSource & {
  evidenceId: number;
  revision: number;
  factId?: number | null;
  factEvidence?: PositionFactEvidence[] | null;
  title: string;
  temporalStatus: string;
  sector?: string | null;
  sectorEvidence?: BodaccNotice[] | null;
  observedOn: string | null;
  affiliationHearingOn?: string | null;
  publishedOn: string | null;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  temporalConflict: boolean;
  declaredRetained: boolean | null;
  personId: string;
  personName: string;
  organizationId: string | null;
  organizationName: string | null;
  corporateMandateOrganization?: { legalUnitId: string; name: string; siren: string } | null;
  employerPersonId: string | null;
  employerPersonName: string | null;
  municipalMandate?: NonNullable<Position["municipalMandate"]> & {
    municipalityCodeLocator: string;
    municipalityNameLocator: string;
    sources: {
      document: string;
      documentKey: string;
      documentUrl: string;
      producer: string;
      license: string;
      locator: string;
      collectedAt: string;
      publishedOn: string | null;
      nature: string;
      source: string;
    }[];
  };
};

export function isCanonicalEntityId(id: string) {
  return /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id);
}

export function canonicalCursor(value: string) {
  return /^\d+$/.test(value) && Number.isSafeInteger(Number(value)) ? value : undefined;
}

export function canonicalEvidenceCursor(value: string) {
  const key = /^(?:proof|notice):([1-9]\d{0,18})$/.exec(value)?.[1];
  return key && BigInt(key) <= 9223372036854775807n ? value : undefined;
}

export function chronologyCursor(value: string) {
  const parts = /^(\d{4}-\d{2}-\d{2})\/(\d{4}-\d{2}-\d{2})\/([1-9]\d{0,18})$/.exec(value);
  if (!parts) return undefined;
  const dates = [parts[1], parts[2]];
  return dates.every((day) => {
    const parsed = new Date(`${day}T00:00:00Z`);
    return day >= "0001-01-01" && !Number.isNaN(parsed.getTime()) && parsed.toISOString().slice(0, 10) === day;
  }) && BigInt(parts[3]) <= 9223372036854775807n ? value : undefined;
}

export function canonicalReference(source: Pick<CanonicalSource, "source" | "observationKey"> & { revision: number }, scope: string) {
  if (!Number.isSafeInteger(source.revision) || source.revision < 1 || !source.observationKey) return undefined;
  const key = Buffer.from(source.observationKey, "utf8").toString("base64url");
  if (key.length > 2048) return undefined;
  return `pg1:${scope}:${source.source}:${source.revision}:${key}`;
}

export const readCanonicalEntity = cache(async (id: string) => {
  const entity = await getApi<CanonicalEntity>(`/api/canonical/entities/${encodeURIComponent(id)}`);
  if (!entity?.evidenceKind) return entity;
  return {
    ...entity,
    publicReferenceId: canonicalReference(entity, entity.evidenceKind === "position" ? "position" : "entity"),
  };
});

export function readCanonicalPositions(id: string, after?: string) {
  return getApi<{ items: CanonicalPosition[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/positions`,
    { after },
  ));
}

export function readCanonicalChronology(id: string, after?: string) {
  return getApi<{ items: CanonicalPosition[]; next: string | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/chronology`,
    { after },
  ));
}

export function readCanonicalDecisions(id: string, after?: string) {
  return getApi<{ items: CanonicalDecision[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/decisions`,
    { after },
  ));
}

export function canonicalDecision(decision: CanonicalDecision): Decision {
  return {
    id: String(decision.evidenceId),
    kind: decision.decisionKind,
    title: decision.title,
    extractedRoleTitle: decision.extractedRoleTitle,
    excerpt: decision.excerpt,
    contextExcerpt: decision.contextExcerpt,
    publishedAt: decision.publishedOn,
    signedAt: decision.signedOn,
    effectiveAt: decision.effectiveOn,
    sources: [{
      ...canonicalEvidence({ ...decision, publicReferenceId: canonicalReference(decision, "decision") }),
      locators: decision.contextLocator && decision.contextLocator !== decision.locator
        ? [decision.contextLocator, decision.locator] : undefined,
      publishedAt: decision.publishedOn,
    }],
  };
}

export function readCanonicalGraph(id: string, filters: { neighborKind?: Kind; from?: string; to?: string; after?: string }) {
  return getApi<CanonicalGraph>(withQuery(
    `/api/canonical/graph/${encodeURIComponent(id)}/neighbors`,
    { ...filters, limit: 30, view: "summary" },
  ));
}

export async function readCanonicalGraphEdgeEvidence(rootId: string, edgeId: number, after?: string) {
  const evidence = await getApi<CanonicalGraphEdgeEvidence>(withQuery(
    `/api/canonical/graph/edges/${edgeId}/evidence`,
    { rootId, after, limit: 25 },
  ));
  if (!evidence) return null;

  return {
    ...evidence,
    proof: graphProofReference(evidence.edgeId, evidence.proof),
    corroboratingProofs: evidence.corroboratingProofs.map(({ edgeId, proof }) => ({
      edgeId,
      proof: graphProofReference(edgeId, proof),
    })),
  };
}

function graphProofReference(edgeId: number, proof: CanonicalGraphProof): CanonicalGraphProof {
  return {
    ...proof,
    publicReferenceId: Number.isSafeInteger(edgeId)
      ? canonicalReference(proof, `edge-${edgeId}`) : undefined,
  };
}

const assertionNatures: Record<string, string> = {
  "official-record": "administrative",
  "official-decision": "official-act",
  declaration: "declaration",
  assertion: "observation",
};

export function canonicalEvidence(
  source: CanonicalSource,
  position?: Pick<CanonicalPosition, "publishedOn" | "declaredRetained" | "effectiveFrom" | "effectiveTo">,
): Evidence {
  const nature = assertionNatures[normalizeStatus(source.assertionKind)];
  return {
    id: source.publicReferenceId ?? source.observationKey,
    title: source.document,
    producer: source.producer,
    dataset: source.source,
    externalId: source.observationKey,
    locator: source.locator,
    url: source.documentUrl,
    references: source.otherReferences,
    version: source.documentVersion,
    license: source.license,
    nature,
    collectedAt: "",
    publishedAt: position?.publishedOn,
    declaredRetained: position?.declaredRetained,
    declaredStartDate: nature === "declaration" ? position?.effectiveFrom : undefined,
    declaredEndDate: nature === "declaration" ? position?.effectiveTo : undefined,
    publicReference: !!source.publicReferenceId,
  };
}

const positionStatuses: Record<string, string> = {
  observed_current: "observed",
  ended: "ended",
  planned: "planned",
  unknown: "documented",
};

export function bodaccEvidence(notice: BodaccNoticeDocument, evidenceId: string): Evidence {
  return {
    id: evidenceId,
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

export function canonicalPosition(position: CanonicalPosition, keyBy: "fact" | "observation" = "fact"): Position {
  const mandate = position.municipalMandate;
  const corporateOrganization = position.corporateMandateOrganization;
  const organizationId = corporateOrganization?.legalUnitId ?? position.organizationId;
  const organizationName = position.organizationName ?? corporateOrganization?.name;
  const factEvidence = position.factEvidence ?? [];
  const corroboratedPosition = factEvidence.some((proof) => proof.kind === "corroborating_position");
  const declaration: PublicDocumentaryEvidence = {
    ...canonicalEvidence({ ...position, publicReferenceId: canonicalReference(position, "position") }, position),
    observedAt: corroboratedPosition ? position.observedOn : undefined,
  };
  const corporateNoticeIds = new Set(factEvidence.flatMap((proof) =>
    proof.kind === "corporate_mandate" ? [proof.documentVersion] : [],
  ));
  const sectorEvidence = (position.sectorEvidence ?? []).filter((notice) => !corporateNoticeIds.has(notice.evidenceId));
  return {
    id: position.factId == null || (corroboratedPosition && keyBy === "observation")
      ? String(position.evidenceId) : `fact:${position.factId}`,
    title: position.title,
    status: position.assertionKind === "declaration" ? "declared" : (positionStatuses[position.temporalStatus] ?? "documented"),
    sector: position.sector,
    observedAt: position.observedOn,
    affiliationHearingOn: position.affiliationHearingOn,
    startDate: position.effectiveFrom,
    endDate: position.effectiveTo,
    dateConflict: position.temporalConflict,
    person: { id: position.personId, name: position.personName, kind: "person" },
    organization: organizationId && organizationName
      ? { id: organizationId, name: organizationName, kind: "organization" } : null,
    employer: position.employerPersonId && position.employerPersonName
      ? { id: position.employerPersonId, name: position.employerPersonName, kind: "person" } : null,
    municipalMandate: mandate && { legalUnitId: mandate.legalUnitId, siren: mandate.siren },
    sources: [{
      ...declaration,
      locators: mandate ? [position.locator, mandate.municipalityNameLocator, mandate.municipalityCodeLocator] : undefined,
    }, ...(mandate?.sources ?? []).map((source): Evidence => ({
      id: source.documentKey,
      title: source.document,
      producer: source.producer,
      dataset: source.source,
      externalId: source.documentKey,
      locator: source.locator,
      url: source.documentUrl,
      license: source.license,
      nature: source.nature,
      collectedAt: source.collectedAt,
      publishedAt: source.publishedOn,
      publicReference: false,
    })), ...sectorEvidence.map((notice) => bodaccEvidence(notice, notice.evidenceId)),
    ...factEvidence.map((proof): PublicDocumentaryEvidence => {
      switch (proof.kind) {
        case "corporate_mandate":
          return {
            ...bodaccEvidence(proof, proof.documentVersion),
            version: proof.documentVersion,
            corporateMandateCorroboration: true,
          };
        case "corporate_registry":
          return {
            ...canonicalEvidence({ ...proof, publicReferenceId: canonicalReference(proof, "entity") }),
            collectedAt: proof.collectedAt,
            publishedAt: proof.publishedOn,
            nature: "legal-register",
          };
        case "appointment":
          return {
            ...canonicalEvidence({ ...proof, publicReferenceId: canonicalReference(proof, "decision") }),
            appointmentEffectiveOn: proof.effectiveOn,
          };
        case "corroborating_position":
          return {
            ...canonicalEvidence({ ...proof, publicReferenceId: canonicalReference(proof, "position") }),
            collectedAt: proof.collectedAt,
            observedAt: proof.observedOn,
            publishedAt: proof.publishedOn,
          };
      }
    })],
  };
}
