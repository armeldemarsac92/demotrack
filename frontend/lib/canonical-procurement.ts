import { cache } from "react";
import { type Evidence, withQuery, getApi } from "@/lib/api";

export type ProcurementRole = "buyer" | "holder";

type ProcurementSource = {
  evidenceId: number;
  source: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  documentUpdatedAt: string | null;
  producer: string;
  license: string;
  locator: string;
};

export type ProcurementTerms = {
  notificationDate: string | null;
  publicationDate: string | null;
  amount: number | null;
  durationMonths: number | null;
  dateConflict: boolean;
};

export type CanonicalContract = ProcurementSource & ProcurementTerms & {
  contractKey: string;
  versionKey: string;
  marketId: string;
  buyerSiret: string;
  buyerIdentifierValid: boolean;
  subject: string | null;
  nature: string | null;
  cpv: string | null;
  procedure: string | null;
  matchedRole: ProcurementRole | null;
  matchedPartyLocator: string | null;
};

export type CanonicalProcurementParty = ProcurementSource & {
  ordinal: number;
  role: ProcurementRole;
  identifierType: string;
  identifier: string;
  identifierValid: boolean;
  siren: string | null;
  modificationKey: string | null;
};

type CanonicalModification = ProcurementSource & ProcurementTerms & {
  ordinal: number;
  number: number;
  modificationKey: string;
};

type ProcurementPage<T, Cursor = string> = { items: T[]; next: Cursor | null };
type OrganizationContracts = ProcurementPage<CanonicalContract> & {
  match?: { identifierType: "SIREN" | "SIRET"; identifier: string } | null;
};

export function procurementKey(value: string) {
  if (value.length <= 512 && value.trim() && !value.includes("\0")) return value;
}

export function procurementEvidenceCursor(value: string) {
  if (/^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n) return value;
}

export function procurementChildCursor(value: string) {
  const [evidence, ordinal, extra] = value.split(":");
  if (extra === undefined && ordinal !== undefined && procurementEvidenceCursor(evidence)
    && /^\d{1,10}$/.test(ordinal) && Number(ordinal) <= 2147483647) return value;
}

export function readOrganizationContracts(id: string, role?: ProcurementRole, after?: string, contractKey?: string) {
  return getApi<OrganizationContracts>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/contracts`, { role, after, contractKey, limit: contractKey ? 1 : 15 },
  ));
}

function contractPath(contractKey: string) {
  return `/api/canonical/contracts/${encodeURIComponent(contractKey)}`;
}

export function readContractVersions(contractKey: string, after?: string) {
  return getApi<ProcurementPage<CanonicalContract>>(withQuery(contractPath(contractKey), { after }));
}

export function readContractVersion(contractKey: string, versionKey: string,
  cursors: { evidenceAfter?: string; partyAfter?: string; modificationAfter?: string }) {
  const path = `${contractPath(contractKey)}/versions/${encodeURIComponent(versionKey)}`;
  return Promise.all([
    getApi<ProcurementPage<CanonicalContract, number>>(withQuery(`${path}/evidence`, { after: cursors.evidenceAfter })),
    getApi<ProcurementPage<CanonicalProcurementParty>>(withQuery(`${path}/parties`, { after: cursors.partyAfter })),
    getApi<ProcurementPage<CanonicalModification>>(withQuery(`${path}/modifications`, { after: cursors.modificationAfter })),
  ]);
}

export const readProcurementLegalUnit = cache((siren: string) =>
  getApi<{ entityId: string; name: string }>(`/api/canonical/legal-units/${encodeURIComponent(siren)}`),
);

export function procurementEvidence(source: ProcurementSource, publishedAt?: string | null, locators?: string[]): Evidence {
  return {
    id: String(source.evidenceId),
    title: source.document,
    dataset: source.source,
    externalId: source.documentKey,
    producer: source.producer,
    url: source.documentUrl,
    version: source.documentVersion,
    updatedAt: source.documentUpdatedAt,
    collectedAt: "",
    license: source.license,
    locator: source.locator,
    locators,
    nature: "procurement-record",
    publishedAt,
    publicReference: false,
  };
}
