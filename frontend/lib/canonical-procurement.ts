import { getApi, readParam, type Evidence, type Query, withQuery } from "@/lib/api";
import { readSourceSegment } from "@/lib/source-evidence";

export type ProcurementRole = "buyer" | "holder";

type ProcurementSource = {
  evidenceId: number;
  observationKey?: string | null;
  sourceReference?: string | null;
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
  matchedPartyKey: string | null;
  matchedPartySourceReference: string | null;
};

export type CanonicalProcurementParty = ProcurementSource & {
  ordinal: number;
  role: ProcurementRole;
  identifierType: string;
  identifierKey: string;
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

function procurementKey(value: string) {
  if (value.length <= 512 && value.trim() && !value.includes("\0")) return value;
}

function procurementEvidenceCursor(value: string) {
  if (/^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n) return value;
}

function procurementChildCursor(value: string) {
  const [evidence, ordinal, extra] = value.split(":");
  if (extra === undefined && ordinal !== undefined && procurementEvidenceCursor(evidence)
    && /^\d{1,10}$/.test(ordinal) && Number(ordinal) <= 2147483647) return value;
}

export function readProcurementSelection(params: Query | URLSearchParams) {
  const query = params instanceof URLSearchParams ? Object.fromEntries([...new Set(params.keys())].map((key) => {
    const values = params.getAll(key);
    return [key, values.length === 1 ? values[0] : values];
  })) : params;
  const requestedRole = readParam(query, "role");
  const role: ProcurementRole | undefined = requestedRole === "buyer" || requestedRole === "holder" ? requestedRole : undefined;
  const market = readParam(query, "marche");
  const version = readParam(query, "version");
  const selection = {
    role,
    after: procurementKey(readParam(query, "after")),
    marche: /^[a-zA-Z0-9_-]+:contract:\d{14}:[0-9a-f]{64}$/.test(market) ? procurementKey(market) : undefined,
    versions: procurementKey(readParam(query, "versions")),
    version: market && version.startsWith(`${market}:`) && /^[0-9a-f]{64}$/.test(version.slice(market.length + 1))
      ? version : undefined,
    preuves: procurementEvidenceCursor(readParam(query, "preuves")),
    parties: procurementChildCursor(readParam(query, "parties")),
    modifications: procurementChildCursor(readParam(query, "modifications")),
  };
  return Object.entries(selection).some(([key, value]) => query[key] !== undefined && value === undefined) ? null : selection;
}

export type ProcurementSelection = NonNullable<ReturnType<typeof readProcurementSelection>>;

export function readOrganizationContracts(id: string, role?: ProcurementRole, after?: string, contractKey?: string) {
  return getApi<OrganizationContracts>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/contracts`, { role, after, contractKey, limit: contractKey ? 1 : 15 },
  ));
}

export async function readOrganizationMarket(id: string, market: string, role?: ProcurementRole) {
  const contracts = await readOrganizationContracts(id, role, undefined, market);
  return contracts?.items.find((item) => item.contractKey === market && (!role || item.matchedRole === role)) ?? null;
}

function contractPath(contractKey: string) {
  return `/api/canonical/contracts/${encodeURIComponent(contractKey)}`;
}

export function readContractVersions(contractKey: string, after?: string) {
  return getApi<ProcurementPage<CanonicalContract>>(withQuery(contractPath(contractKey), { after }));
}

function contractVersionPath(contractKey: string, versionKey: string) {
  return `${contractPath(contractKey)}/versions/${encodeURIComponent(versionKey)}`;
}

function readContractVersionEvidence(contractKey: string, versionKey: string, after?: string, limit?: number) {
  return getApi<ProcurementPage<CanonicalContract, number>>(withQuery(
    `${contractVersionPath(contractKey, versionKey)}/evidence`, { after, limit },
  ));
}

export async function readPublishedContractVersion(contractKey: string, versionKey: string, after?: string, limit?: number) {
  const evidence = await readContractVersionEvidence(contractKey, versionKey, after, limit);
  if (!evidence) return null;
  // An exhausted cursor leaves the version accessible, with an empty evidence page.
  const contract = evidence.items[0] ?? (after
    ? (await readContractVersionEvidence(contractKey, versionKey, undefined, 1))?.items[0]
    : undefined);
  return contract ? { evidence, contract } : null;
}

export function readContractVersion(contractKey: string, versionKey: string,
  cursors: { evidenceAfter?: string; partyAfter?: string; modificationAfter?: string }) {
  const path = contractVersionPath(contractKey, versionKey);
  return Promise.all([
    readPublishedContractVersion(contractKey, versionKey, cursors.evidenceAfter),
    getApi<ProcurementPage<CanonicalProcurementParty>>(withQuery(`${path}/parties`, { after: cursors.partyAfter })),
    getApi<ProcurementPage<CanonicalModification>>(withQuery(`${path}/modifications`, { after: cursors.modificationAfter })),
  ]);
}

export function procurementEvidence(source: ProcurementSource, publishedAt?: string | null): Evidence {
  const reference = source.sourceReference?.startsWith("pg1:") ? readSourceSegment(source.sourceReference)?.id : undefined;
  return {
    id: reference ?? String(source.evidenceId),
    title: source.document,
    dataset: source.source,
    externalId: source.documentKey,
    observationKey: source.observationKey,
    producer: source.producer,
    url: source.documentUrl,
    version: source.documentVersion,
    updatedAt: source.documentUpdatedAt,
    collectedAt: "",
    license: source.license,
    locator: source.locator,
    nature: "procurement-record",
    publishedAt,
    publicReference: !!reference,
  };
}
