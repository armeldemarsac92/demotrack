import { getApi } from "@/lib/api";
import { type CanonicalEntity } from "@/lib/canonical-graph";

type OrganizationProof = Pick<CanonicalEntity, "source" | "revision" | "observationKey">;

type OrganizationLegalUnit = {
  legalUnit: {
    entityId: string;
    name: string;
    siren: string;
    headquartersSiret: string | null;
    proof: OrganizationProof;
  };
  identifierProof: OrganizationProof & {
    registryIdentifiers: string[];
    usageName?: string | null;
  };
};

export async function readOrganizationLegalUnit(entity: Pick<CanonicalEntity, "id"> & OrganizationProof) {
  const registration = await getApi<OrganizationLegalUnit>(`/api/canonical/entities/${encodeURIComponent(entity.id)}/legal-unit`);
  const proof = registration?.identifierProof;
  return proof?.source === entity.source && proof.revision === entity.revision && proof.observationKey === entity.observationKey
    ? registration : null;
}
