import { cache } from "react";
import { getApi, type CanonicalEntity, type Evidence, type OrganizationSector } from "@/lib/api";
import { readProfileEntity } from "@/lib/profile-reads";
import { readSourceSegment } from "@/lib/source-evidence";

type Observation = Pick<CanonicalEntity, "source" | "revision" | "observationKey" | "sourceReference">;

type RegistrationProof = Observation & {
  documentKey: string;
  documentUrl: string;
  documentVersion: string;
  documentSha256: string;
};

type LegalUnit = {
  entityId: string;
  siren: string;
  name: string;
  acronym: string | null;
  legalForm: string;
  sector: OrganizationSector | null;
  activityCode: string | null;
  administrativeState: string;
  createdOn: string | null;
  closedOn: string | null;
  headquartersSiret: string | null;
  proof: RegistrationProof;
};

type OrganizationLegalUnit = {
  legalUnit: LegalUnit;
  identifierProof: RegistrationProof & {
    organizationId: string;
    registryIdentifiers: string[];
    usageName: string | null;
    relation: "register" | "registration" | "identity";
  };
};

export function organizationSiren(id: string) {
  return /^(?:siren:|(?:canonical:organization:)?entreprises:(?:siren:)?)?([0-9]{9})$/.exec(id)?.[1];
}

function isValidSiren(siren: string) {
  if (!/^[0-9]{9}$/.test(siren) || siren === "000000000") return false;
  const checksum = Array.from(siren).reduce((sum, character, index) => {
    const digit = Number(character) * (index % 2 === 0 ? 1 : 2);
    return sum + (digit > 9 ? digit - 9 : digit);
  }, 0);
  return checksum % 10 === 0;
}

function sameObservation(proof: Observation, observation: Observation) {
  return proof.source === observation.source && proof.revision === observation.revision
    && proof.observationKey === observation.observationKey && !!proof.sourceReference
    && proof.sourceReference === observation.sourceReference;
}

async function readRegistrationEvidence(proof: RegistrationProof) {
  const source = proof.sourceReference && readSourceSegment(proof.sourceReference);
  if (!source || !source.id.startsWith("pg1:organization:")) return null;
  const evidence = await getApi<Evidence>(source.endpoint);
  return evidence?.id === source.id && evidence.publicReference && evidence.dataset === proof.source
    && evidence.observationKey === proof.observationKey && evidence.externalId === proof.documentKey
    && evidence.version === proof.documentVersion && evidence.url === proof.documentUrl
    ? { ...evidence, revision: proof.revision } : null;
}

export const readLegalUnitProfile = cache(async (siren: string) => {
  if (!isValidSiren(siren)) return null;
  const legalUnit = await getApi<LegalUnit>(`/api/canonical/legal-units/${siren}`);
  if (legalUnit?.siren !== siren || legalUnit.proof.source !== "entreprises") return null;
  const evidence = await readRegistrationEvidence(legalUnit.proof);
  return evidence ? { legalUnit, evidence } : null;
});

export async function readOrganizationLegalUnit(organization: CanonicalEntity) {
  const relation = organization.source === "dila" ? "registration" : organization.source === "lobbying" ? "identity"
    : organization.source === "entreprises" ? "register" : null;
  if (!relation) return null;
  const match = await getApi<OrganizationLegalUnit>(
    `/api/canonical/entities/${encodeURIComponent(organization.id)}/legal-unit`,
  );
  if (!match) return null;
  const { identifierProof, legalUnit } = match;
  if (identifierProof.organizationId !== organization.id || identifierProof.relation !== relation
    || !sameObservation(identifierProof, organization)
    || identifierProof.documentVersion !== organization.documentVersion
    || identifierProof.documentUrl !== organization.documentUrl
    || !identifierProof.registryIdentifiers.includes(`siren:${legalUnit.siren}`)
    || (relation === "register"
      ? legalUnit.entityId !== organization.id || !sameObservation(legalUnit.proof, organization)
      : legalUnit.entityId === organization.id)) return null;

  const [registration, independentIdentifierEvidence] = await Promise.all([
    readLegalUnitProfile(legalUnit.siren),
    relation === "register" ? null : readRegistrationEvidence(identifierProof),
  ]);
  if (!registration || registration.legalUnit.entityId !== legalUnit.entityId
    || !sameObservation(legalUnit.proof, registration.legalUnit.proof)
    || legalUnit.proof.documentKey !== registration.legalUnit.proof.documentKey
    || legalUnit.proof.documentUrl !== registration.legalUnit.proof.documentUrl
    || legalUnit.proof.documentVersion !== registration.legalUnit.proof.documentVersion
    || legalUnit.proof.documentSha256 !== registration.legalUnit.proof.documentSha256) return null;

  const identifierEvidence = relation === "register" ? registration.evidence : independentIdentifierEvidence;
  return identifierEvidence ? { ...registration, identifierProof, identifierEvidence } : null;
}

export async function hasLegalUnitLobbyingRegistrant(legalUnit: LegalUnit) {
  const profile = await readProfileEntity(`lobbying:org:SIREN:${legalUnit.siren}`, "organization", "canonical");
  if (profile?.canonical?.source !== "lobbying") return false;
  const registration = await readOrganizationLegalUnit(profile.canonical);
  return registration?.identifierProof.relation === "identity" && registration.legalUnit.entityId === legalUnit.entityId;
}
