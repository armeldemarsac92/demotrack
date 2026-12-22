import { isEntityId, sourcePath, type Evidence } from "@/lib/api";

export const documentarySourceLabels: Record<string, string> = {
  "hatvp-mobility-opinions": "Avis de mobilité de la HATVP",
  lobbying: "Répertoire HATVP des représentants d’intérêts",
  "assemblee-hearings": "Auditions de l’Assemblée nationale",
  "senat-hearings": "Auditions du Sénat",
  "idf-regional-councillors": "Conseil régional d’Île-de-France",
  "rne-regional-councillors": "Répertoire national des élus · Conseillers régionaux",
  "morbihan-energies-committee": "Comité syndical de Morbihan Énergies",
  biographies: "Notice biographique officielle",
  "ecologie-biographies": "Notice de la Transition écologique",
  "bercy-biographies": "Communiqué de nomination de Bercy",
  "employer-affiliation": "Site de l’employeur",
  "groupe-sos-news": "Publications du Groupe SOS",
  "france-invest-studies": "Études de France Invest",
  decp: "Données essentielles de la commande publique",
};

const canonicalId = /^pg1:(?:person|organization(?:-via-[1-9]\d{0,18})?|relationship|institutional_attachment|entity|position|decision|official_holder_attestation|declaration|interest|ballot|vote|amendment|amendment-author|declared-employment|lobbying_activity|lobbying_exercise|lobbying_client|public_contract|edge-[1-9]\d{0,18}):[A-Za-z0-9_-]{1,64}:[1-9]\d{0,18}:[a-zA-Z0-9_-]{1,2048}$/;

export function readSourceSegment(segment: string) {
  try {
    const id = decodeURIComponent(segment);
    if (id.startsWith("pg1:")) {
      return id.length <= 2200 && canonicalId.test(id)
        ? { id, endpoint: `/api/canonical/sources/${encodeURIComponent(id)}` }
        : null;
    }
    return isEntityId(id) ? { id, endpoint: `/api/sources/${encodeURIComponent(id)}` } : null;
  } catch {
    return null;
  }
}

export function sourcePermalink({ id, publicReference, sourceReference }: Pick<Evidence, "id" | "publicReference" | "sourceReference">) {
  if (publicReference !== false && sourceReference?.startsWith("pg1:")) {
    const reference = readSourceSegment(sourceReference);
    if (reference) return sourcePath(reference.id);
  }
  const allowed = id.startsWith("pg1:") ? publicReference === true : publicReference !== false;
  return allowed ? sourcePath(id) : null;
}

export type CanonicalFact = {
  evidenceId: number;
  source: string;
  revision: number;
  assertionKind: string;
  observationKey: string;
  locator: string | null;
  observedOn?: string | null;
  otherReferences: string[] | null;
  producer: string;
  document: string;
  documentUrl: string;
  documentKey: string;
  documentVersion: string;
  license: string;
  publishedOn?: string | null;
  collectedAt: string;
  recordUrl?: string | null;
  filedAt?: string | null;
  declarationKey?: string | null;
  declarationVersion?: string | null;
  sourceReference?: string | null;
};

const assertionNatures: Record<string, string> = {
  official_record: "administrative", official_decision: "official-act", assertion: "observation",
};

export function canonicalEvidence(fact: CanonicalFact): Evidence {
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
    filedAt: fact.filedAt,
    declarationId: fact.declarationKey,
    declarationVersion: fact.declarationVersion,
    references: fact.recordUrl ? [] : fact.otherReferences,
    url: fact.documentUrl,
    version: fact.documentVersion,
    license: fact.license,
    nature: assertionNatures[fact.assertionKind] ?? fact.assertionKind,
    collectedAt: fact.collectedAt,
  };
}
