import { cache } from "react";

export type Kind = "organization" | "person";
export type Career = "mixed" | "private-to-public" | "public-to-private" | "institutional" | "cabinet-to-lobbying" | "collaboration-to-lobbying";
export type OrganizationSector = "public" | "associative" | "international" | "mixed";
type DatePrecision = "year" | "month" | "day" | "second";

export type AttestedPeriod = {
  startsOn: string | null;
  endsOn: string | null;
  startRaw: string | null;
  endRaw: string | null;
  startPrecision: DatePrecision | null;
  endPrecision: DatePrecision | null;
  startLocator: string | null;
  endLocator: string | null;
};

export type PositionPeriods = {
  mandatePeriod?: AttestedPeriod | null;
  functionPeriod?: AttestedPeriod | null;
};

export type Entity = {
  id: string;
  name: string;
  kind: Kind;
  subtitle?: string | null;
};

export type LobbyingOrganization = Entity & { kind: "organization" };

export type PositionRevisionEvidence = {
  title: string;
  producer: string;
  url: string;
  license: string;
  sha256: string;
  locator: string;
  version: string;
  collectedAt: string;
  publishedAt: string | null;
  correctedFields: ("debut" | "fin" | "fonction" | "organisme")[];
};

export type Evidence = PositionPeriods & {
  correctionHistory?: PositionRevisionEvidence[] | null;
  id: string;
  sha256?: string | null;
  publicReference?: boolean;
  sourceReference?: string | null;
  producer: string;
  dataset: string;
  externalId: string;
  observationKey?: string | null;
  url: string;
  title: string;
  collectedAt: string;
  publishedAt?: string | null;
  observedAt?: string | null;
  updatedAt?: string | null;
  filename?: string | null;
  license: string;
  locator?: string | null;
  excerpt?: string | null;
  contextExcerpt?: string | null;
  authorityExcerpt?: string | null;
  signatureExcerpt?: string | null;
  nature?: string | null;
  recordUrl?: string | null;
  references?: string[] | null;
  version?: string | null;
  revision?: number | null;
  locators?: string[] | null;
  closure?: { date: string; precision: "day"; raw: string; locator: string } | null;
  depositType?: string | null;
  filedAt?: string | null;
  filedPrecision?: DatePrecision | null;
  declarationId?: string | null;
  declarationVersion?: string | null;
  isDeclaredPosition?: boolean;
  isDeclarationReading?: boolean;
  declaredRetained?: boolean | null;
  declaredStartDate?: string | null;
  declaredEndDate?: string | null;
  declaredStartDateRaw?: string | null;
  declaredEndDateRaw?: string | null;
  declaredStartDatePrecision?: DatePrecision | null;
  declaredEndDatePrecision?: DatePrecision | null;
  declaredDateConflict?: boolean | null;
  declarationReference?: string | null;
  originalSourceReference?: string | null;
  electedAt?: string | null;
  sourceStatus?: string | null;
  effectiveOn?: string | null;
  positionEvidenceKind?: string | null;
  positionSector?: string | null;
  positionSiren?: string | null;
  positionTitle?: string | null;
  positionOrganization?: string | null;
  positionOrganizationId?: string | null;
  positionStartDate?: string | null;
  positionStartPrecision?: DatePrecision | null;
  positionStartRaw?: string | null;
  positionEndDate?: string | null;
  positionEndPrecision?: DatePrecision | null;
  positionEndRaw?: string | null;
  positionDateConflict?: boolean;
  positionStatus?: string | null;
  isHearing?: boolean;
  hearingAt?: string | null;
  positionSignedAt?: string | null;
  positionEffectiveOn?: string | null;
};

export type Position = PositionPeriods & {
  hearing?: Hearing | null;
  affiliationRole?: string | null;
  legalIdentity?: { siren: string; sources: Evidence[] };
  id: string;
  title: string;
  status: string;
  temporalStatus?: string;
  sector?: string | null;
  kind?: string;
  startDate?: string | null;
  startPrecision?: DatePrecision | null;
  startDateRaw?: string | null;
  endDate?: string | null;
  endPrecision?: DatePrecision | null;
  endDateRaw?: string | null;
  dateConflict?: boolean | null;
  observedAt?: string | null;
  publishedAt?: string | null;
  filedAt?: string | null;
  filedPrecision?: DatePrecision | null;
  factId?: number | null;
  declaredRetained?: boolean | null;
  person?: Entity | null;
  employer?: Entity | null;
  organization?: Entity | null;
  sources: Evidence[];
};

export type Related = Entity & { sources: Evidence[]; directoryGrouping?: boolean };

export type Organization = Entity & {
  canonicalId?: string | null;
  acronym?: string | null;
  mission?: string | null;
  website?: string | null;
  siren?: string | null;
  siret?: string | null;
  municipalityCode?: string | null;
  sectors?: string[] | null;
  lobbyingCategories?: string[] | null;
  lobbyingOrganization?: Entity | null;
  lobbyingOrganizations?: LobbyingOrganization[];
  formerNames?: string[] | null;
  isDirectory?: boolean;
  legalIdentity?: {
    name: string;
    activityCode?: string | null;
    legalForm: string;
    organizationSector?: OrganizationSector | null;
    administrativeStatus: string;
    createdAt?: string | null;
    closedAt?: string | null;
    headquartersSiret?: string | null;
    sources: Evidence[];
  } | null;
  sources: Evidence[];
  parents: Related[];
  children: Related[];
  positions: Position[];
};

type ParliamentaryFact = {
  label: string;
  source: string;
  personId: string;
  sourceId: string;
  sourceReference: string | null;
};

export type CanonicalEntity = Entity & {
  sourceId: string;
  source: string;
  revision: number;
  observationKey: string;
  declaredProfessions?: ParliamentaryFact[];
  parliamentaryMandates?: (ParliamentaryFact & { chamberId: string })[];
  producer: string;
  document: string;
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  documentSha256: string;
  license: string;
  locator: string;
  observedOn: string | null;
  identityState?: string | null;
  organizationKind?: string | null;
  originalType?: string | null;
  acronym?: string | null;
  mission?: string | null;
  website?: string | null;
  formerNames?: string[] | null;
  usageName?: string | null;
  lobbyingCategories?: string[] | null;
  sectors?: string[] | null;
  registryIdentifiers?: string[] | null;
  sourceReference?: string | null;
};

export type CanonicalRelationship = {
  evidenceId: number;
  subjectId: string;
  subjectName: string;
  objectId: string;
  objectName: string;
  relationshipType: "DIRECTORY_GROUPING" | "PART_OF";
  sourceReference: string | null;
  locator: string | null;
  documentUrl: string | null;
  document: string;
  producer: string;
  observedOn: string | null;
};

export type Hearing = { on: string | null };

export type BodaccNotice = {
  evidenceId: string;
  documentSha256: string;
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
  transition?: string | null;
  effectiveOn?: string | null;
};

type CorporateProof = {
  corporateMandateOrganization?: { legalUnitId: string; name: string; siren: string; sourceReference: string } | null;
  corporateMandate?: { siren: string; notices: BodaccNotice[] } | null;
};

type CareerEvidence = PositionPeriods & CorporateProof & {
  sector?: string | null;
  evidenceId: number;
  kind?: string;
  sourceReference?: string | null;
  source: string;
  revision: number;
  assertionKind: string;
  observationKey: string;
  title: string;
  locator: string;
  producer: string;
  document: string;
  documentUrl: string;
  documentKey: string;
  documentVersion: string;
  documentSha256?: string | null;
  license: string;
  otherReferences: string[];
  effectiveFrom?: string | null;
  effectiveFromPrecision?: DatePrecision | null;
  effectiveFromRaw?: string | null;
  effectiveTo?: string | null;
  effectiveToPrecision?: DatePrecision | null;
  effectiveToRaw?: string | null;
  temporalConflict: boolean;
  temporalStatus: string;
  observedOn?: string | null;
  publishedOn?: string | null;
  collectedAt: string;
  hearing?: Hearing | null;
  signedOn?: string | null;
  effectiveOn?: string | null;
  organizationName?: string | null;
  organizationId?: string | null;
  filedOn?: string | null;
  filedPrecision?: DatePrecision | null;
  declaredRetained?: boolean | null;
  isDeclarationReading?: boolean;
  declarationReference?: string | null;
  originalSourceReference?: string | null;
  declarationId?: string | null;
  declarationVersion?: string | null;
  correctionHistory?: Evidence["correctionHistory"];
};

type EmployerProof = Omit<CareerEvidence, "title" | "temporalConflict" | "temporalStatus"> & {
  title?: string | null;
};

export type CanonicalPosition = PositionPeriods & CorporateProof & {
  positionKind: string;
  evidenceId: number;
  personId?: string | null;
  personName: string;
  organizationId: string | null;
  organizationName: string | null;
  title: string;
  assertionKind: string;
  temporalStatus: string;
  sector?: string | null;
  temporalConflict?: boolean;
  hearing?: Hearing | null;
  affiliationRole?: string | null;
  affiliationHearingOn?: string | null;
  publishedOn?: string | null;
  effectiveFrom: string | null;
  effectiveTo: string | null;
  effectiveFromPrecision: DatePrecision | null;
  effectiveToPrecision: DatePrecision | null;
  effectiveFromRaw?: string | null;
  effectiveToRaw?: string | null;
  filedOn?: string | null;
  filedPrecision?: DatePrecision | null;
  declaredRetained?: boolean | null;
  isDeclarationReading?: boolean;
  declarationReference?: string | null;
  originalSourceReference?: string | null;
  observedOn: string | null;
  document: string;
  documentUrl: string;
  documentVersion?: string | null;
  sourceReference: string | null;
  supportingSourceReference: string | null;
  factId?: number | null;
  factEvidence?: CareerEvidence[];
  parliamentaryEmployer?: {
    id: string;
    name: string;
    chamber: string;
    actor: EmployerProof;
    mandate: EmployerProof;
  } | null;
  municipalMandate?: {
    municipalityCode: string;
    municipalityCodeLocator: string;
    municipalityNameLocator: string;
    siren: string;
    legalUnitId: string;
    checkedAt: string;
    sources: {
      documentKey: string;
      documentUrl: string;
      documentSha256: string;
      producer: string;
      document: string;
      license: string;
      publishedOn: string | null;
      collectedAt: string;
      source: string;
      locator: string;
      nature: string;
      sourceReference?: string | null;
    }[];
  } | null;
};

export type TimingEvidence = {
  id: string;
  origin: "corroborated" | "archived";
  documentKey: string;
  version: string;
  sha256: string;
  url: string;
  license: string;
  collectedAt: string;
  observedAt: string;
  sections: {
    id: string;
    recordUrl: string;
    locator: string;
    sha256?: string | null;
    reading?: string | null;
    verification?: string | null;
    citations: { passage: number; citation: string }[];
  }[];
};

export type Decision = {
  contextExcerpt?: string | null;
  extractedRoleTitle?: string | null;
  governmentRole?: string | null;
  id: string;
  kind: string;
  title: string;
  nor?: string | null;
  publishedAt?: string | null;
  signedAt?: string | null;
  effectiveAt?: string | null;
  silentActArticles?: string[] | null;
  timingEvidence?: TimingEvidence | null;
  excerpt?: string | null;
  sources: Evidence[];
};

export type Vote = {
  id: string;
  number: string;
  title: string;
  date?: string | null;
  position: string;
  mandateId?: string | null;
  byDelegation?: boolean | null;
  delegatorId?: string | null;
  sourceStatus?: string | null;
  positionReasonCode?: string | null;
  sources: Evidence[];
};

export type ProcurementParty = {
  id: string;
  identifier: string;
  identifierType: string;
  sources: Evidence[];
};

export type ContractChange = {
  id: string;
  number: number;
  notificationDate?: string | null;
  publicationDate?: string | null;
  amount?: string | null;
  durationMonths?: number | null;
  dateConflict?: boolean | null;
  suppliers: ProcurementParty[];
  sources: Evidence[];
};

export type Contract = ContractChange & {
  contractId: string;
  marketId: string;
  object: string;
  cpv?: string | null;
  procedure?: string | null;
  buyer: ProcurementParty;
  modifications: ContractChange[];
};

export type LobbyingExercise = {
  id: string;
  startsAt?: string | null;
  endsAt?: string | null;
  publishedAt?: string | null;
  expenseBandEuro?: string | null;
  sources: Evidence[];
};

export type LobbyingAction = {
  types: string[];
  publicOfficialCategories: string[];
  decisionTypes: string[];
  beneficiaries: string[];
  sources: Evidence[];
};

export type LobbyingActivity = {
  id: string;
  subject: string;
  publishedAt?: string | null;
  domains: string[];
  exercise: LobbyingExercise;
  actions: LobbyingAction[];
  sources: Evidence[];
};

export type LobbyingClient = {
  id: string;
  name: string;
  externalId: string;
  identifierType?: string | null;
  isFormer?: boolean | null;
  clientOrganizationId?: string | null;
  addedAt?: string | null;
  deactivatedAt?: string | null;
  ceasedOn?: string | null;
  sources: Evidence[];
};

export type Person = Entity & {
  resolutionStatus: string;
  positions: Position[];
  decisions?: Decision[];
  declaredProfessions?: { label: string; evidence: Evidence }[];
};

export type IdentityLink = {
  method: string;
  referenceId: string | null;
  aliasSource?: string | null;
  // Historical property name for a declaration identity proof.
  hatvpProof?: object | null;
};

export type OrganizationIdentity = {
  id: string;
  canonicalId: string;
  state: "source_identity" | "ambiguous" | "corroborated";
  identities: (Entity & { kind: "organization"; source: string })[];
  candidates?: {
    id: string;
    name: string;
    source: string;
    method: "organization_presence";
    sources: [Evidence, Evidence];
  }[];
  links: {
    method: "official_organization_registration" | "exact_regional_council" | "exact_legal_unit_siren" | "organization_presence";
    canonicalId: string;
    aliasId: string;
    ruleVersion: number;
    referenceId: string;
    authority: string | null;
    identifier: string;
    sources: [Evidence, Evidence];
  }[];
};

export type VerifiedIdentity = Entity & {
  identities: (Entity & { source?: string })[];
  links?: IdentityLink[];
  sources: Evidence[];
};

export type Paged<T> = {
  items: T[];
  page: number;
  pageSize: number;
  hasMore: boolean;
};

export type Statistics = {
  organizations: number;
  directories?: number;
  persons: number;
  positions: number;
  hierarchyLinks: number;
  sources: number;
};

export type ImportRun = {
  source: string;
  startedAt: string;
  finishedAt?: string | null;
  publishedAt?: string | null;
  lastSuccessfulAt?: string | null;
  acceptedPublishedAt?: string | null;
  lastAcceptedAt?: string | null;
  projectionPending?: boolean;
  status: string;
  received?: number | null;
  valid?: number | null;
  rejected?: number | null;
  unresolved?: number | null;
  duplicates?: number | null;
  contradictions?: number | null;
};

export type SourceCheck = {
  source: string;
  checkedAt?: string | null;
  lastSuccessAt?: string | null;
  status: "checked" | "failed" | "pending";
  nextDueAt?: string | null;
  scheduleStatus?: "running" | "interrupted" | "late" | "checked" | "failed" | null;
};

export type GraphQuality = {
  checkedAt: string;
  contradictoryDates: number;
  unresolvedIdentityGroups: number;
};

export type Graph = {
  nodes: Entity[];
  edges: { from: string; to: string; label: string; sources: Evidence[] }[];
  truncated?: boolean;
};

export type Query = Record<string, string | string[] | undefined>;

export const MAX_SEARCH_LENGTH = 120;
export const MAX_PAGE = 2000;
export const DECLARED_COLLABORATIONS_TIMEOUT_MS = 30_000;
export const INSTITUTIONAL_SEARCH_TIMEOUT_MS = 20_000;

export function readParam(query: Query, key: string) {
  const value = query[key];
  return typeof value === "string" ? value : "";
}

export function readPage(query: Query) {
  const value = Number(readParam(query, "page"));
  return Number.isSafeInteger(value) && value > 0 && value <= MAX_PAGE ? value : 1;
}

export function isEntityId(value: string) {
  return /^[a-z0-9:_ -]{1,128}$/i.test(value) ||
    (value.length <= 128 && /^[a-zA-Z0-9_-]+:organization:(?:hors-ue|ridet|tva):[-a-zA-Z0-9_: ./#]+$/.test(value)) ||
    /^(?:canonical:organization:)?reading:[a-f0-9]{64}:organization:[a-f0-9]{64}$/.test(value);
}

export function readEntitySegment(segment: string): string | null {
  try {
    const id = decodeURIComponent(segment);
    // Imported person keys can contain document hashes or a publication URL.
    const sourceKey = id.length > 128 && id.length <= 2048 && /^[a-z0-9_-]+:[\x20-\x7e]+$/i.test(id);
    return isEntityId(id) || sourceKey ? id : null;
  } catch {
    return null;
  }
}

export function readKind(value: string): Kind | undefined {
  if (value === "person" || value === "organization") return value;
}

export function readCareer(value: string): Career | undefined {
  if (value === "mixed" || value === "private-to-public" || value === "public-to-private" || value === "institutional" ||
      value === "cabinet-to-lobbying" || value === "collaboration-to-lobbying") return value;
}

export const careerFilterKeys = ["source", "sector", "roleKind", "proofNature", "fromYear", "toYear"] as const;
export type CareerFilters = Partial<Record<typeof careerFilterKeys[number], string>>;

export function readCareerFilters(query: Query): CareerFilters {
  return Object.fromEntries(careerFilterKeys.map((key) => [key, readParam(query, key) || undefined]));
}

export function readSearch(query: Query) {
  return {
    q: readParam(query, "q").trim().slice(0, MAX_SEARCH_LENGTH),
    kind: readKind(readParam(query, "kind")),
    career: readCareer(readParam(query, "career")),
  };
}

export function withQuery(path: string, query: Record<string, string | number | undefined>) {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (value !== undefined && value !== "") params.set(key, String(value));
  }
  const search = params.toString();
  return search ? `${path}?${search}` : path;
}

export function fetchApi(path: string, timeoutMs = 10_000) {
  const origin = process.env.DEMOTRACK_API_URL ?? "http://localhost:5080";
  return fetch(new URL(path, origin), {
    cache: "no-store",
    redirect: "error",
    signal: AbortSignal.timeout(timeoutMs),
    headers: { Accept: "application/json" },
  });
}

export async function getApi<T>(path: string, timeoutMs?: number): Promise<T | null> {
  const response = await fetchApi(path, timeoutMs);
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  return response.json();
}

export async function readApi<T>(path: string, timeoutMs?: number): Promise<T> {
  const result = await getApi<T>(path, timeoutMs);
  if (result === null) throw new Error("Ressource API indisponible");
  return result;
}

export function isCanonicalEntityId(id: string) {
  return /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id);
}

export function readPositionCursor(query: Query) {
  const after = readParam(query, "after");
  return /^\d+$/.test(after) && Number.isSafeInteger(Number(after)) ? after : undefined;
}

export function readChronologyCursor(query: Query) {
  const after = readParam(query, "after");
  const parts = /^(\d{4}-\d{2}-\d{2})\/(\d{4}-\d{2}-\d{2})\/([1-9]\d{0,18})$/.exec(after);
  if (!parts) return undefined;
  const [, from, observed, evidenceId] = parts;
  const validDates = [from, observed].every((day) => {
    const parsed = new Date(`${day}T00:00:00Z`);
    return day >= "0001-01-01" && !Number.isNaN(parsed.getTime()) && parsed.toISOString().slice(0, 10) === day;
  });
  return validDates && BigInt(evidenceId) <= 9223372036854775807n ? after : undefined;
}

export const readCanonicalEntity = cache((id: string, observed = false) =>
  getApi<CanonicalEntity>(`/api/canonical/entities/${encodeURIComponent(id)}${observed ? "?observed=true" : ""}`),
);

export function readCanonicalPositions(id: string, after?: string) {
  return getApi<{ items: CanonicalPosition[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/positions`,
    { after },
  ));
}

export function readCanonicalChronology(id: string, after?: string, page?: number) {
  return getApi<{ items: CanonicalPosition[]; next: string | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/chronology`,
    { limit: 24, after, page },
  ));
}

export function readCanonicalRelationships(id: string, after?: number) {
  return getApi<{ items: CanonicalRelationship[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/relationships`,
    { after, limit: 25 },
  ));
}

export function entityPath(entity: Pick<Entity, "kind" | "id">) {
  return `/${entity.kind === "person" ? "personnes" : "organisations"}/${encodeURIComponent(entity.id)}`;
}

export function graphPath(entity: Pick<Entity, "kind" | "id">) {
  return withQuery("/explorer", { kind: entity.kind, id: entity.id });
}

export function sourcePath(id: string) {
  return `/sources/${encodeURIComponent(id)}`;
}

export function externalLink(value?: string | null) {
  if (!value) return null;
  try {
    const url = new URL(value);
    if (["http:", "https:"].includes(url.protocol) && !url.username && !url.password) return value;
  } catch {
    return null;
  }
  return null;
}
