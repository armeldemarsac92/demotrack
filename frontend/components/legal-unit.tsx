import Link from "next/link";
import { EvidenceList } from "@/components/evidence";
import { entityPath, type Organization } from "@/lib/api";
import { type readLegalUnitProfile, type readOrganizationLegalUnit } from "@/lib/canonical-legal-units";
import { formatDate } from "@/lib/format";

type LegalIdentity = NonNullable<Organization["legalIdentity"]>;
type LegalUnitProfile = NonNullable<Awaited<ReturnType<typeof readLegalUnitProfile>>>;
type OrganizationRegistration = NonNullable<Awaited<ReturnType<typeof readOrganizationLegalUnit>>>;

const sectorLabels = {
  public: "Public",
  associative: "Associatif",
  international: "International",
  mixed: "Économie mixte",
};

const administrativeStatuses: Record<string, string> = { A: "Active", C: "Cessée" };

export function LegalIdentitySection({ identity, siren, acronym }: {
  identity: LegalIdentity;
  siren?: string;
  acronym?: string | null;
}) {
  const sector = identity.organizationSector && sectorLabels[identity.organizationSector];
  return (
    <section className="profile-section" id={siren ? "unite-legale" : undefined}>
      <h2>Identité juridique</h2>
      <dl className="metadata">
        <div><dt>Dénomination</dt><dd>{identity.name}</dd></div>
        {acronym && <div><dt>Sigle</dt><dd>{acronym}</dd></div>}
        {siren && <div><dt>SIREN</dt><dd>{siren}</dd></div>}
        <div><dt>Catégorie juridique</dt><dd>{identity.legalForm}</dd></div>
        {sector && <div><dt>Secteur de l’unité légale</dt><dd>{sector}</dd></div>}
        {identity.activityCode && <div><dt>Activité principale</dt><dd>{identity.activityCode}</dd></div>}
        <div><dt>État administratif</dt><dd>{administrativeStatuses[identity.administrativeStatus] ?? "Inconnu"}</dd></div>
        {identity.createdAt && <div><dt>Création</dt><dd>{formatDate(identity.createdAt)}</dd></div>}
        {identity.closedAt && <div><dt>Fermeture</dt><dd>{formatDate(identity.closedAt)}</dd></div>}
        {identity.headquartersSiret && <div><dt>SIRET du siège</dt><dd>{identity.headquartersSiret}</dd></div>}
      </dl>
      <EvidenceList sources={identity.sources} label={siren ? "Vérification dans l’Annuaire des entreprises" : undefined} />
    </section>
  );
}

export function LegalUnitIdentity({ legalUnit, evidence }: LegalUnitProfile) {
  return <LegalIdentitySection siren={legalUnit.siren} acronym={legalUnit.acronym} identity={{
    name: legalUnit.name,
    legalForm: legalUnit.legalForm,
    organizationSector: legalUnit.sector,
    activityCode: legalUnit.activityCode,
    administrativeStatus: legalUnit.administrativeState,
    createdAt: legalUnit.createdOn,
    closedAt: legalUnit.closedOn,
    headquartersSiret: legalUnit.headquartersSiret,
    sources: [evidence],
  }} />;
}

export function OrganizationLegalRegistration({ registration }: { registration: OrganizationRegistration }) {
  const { legalUnit, evidence, identifierProof, identifierEvidence } = registration;
  if (identifierProof.relation === "register") return <LegalUnitIdentity legalUnit={legalUnit} evidence={evidence} />;

  const isService = identifierProof.relation === "registration";
  const serviceSirets = isService
    ? [...new Set(identifierProof.registryIdentifiers.filter((identifier) => identifier.startsWith("siret:")))]
    : [];
  const serviceSiret = serviceSirets.length === 1 ? serviceSirets[0].slice(6) : null;
  return (
    <section className="profile-section" id="unite-legale">
      <h2>Unité légale</h2>
      <p>{isService ? "Rattachement du service à cette unité légale" : "Même identité juridique que l’unité légale"}</p>
      <p><Link className="text-link" href={entityPath({ kind: "organization", id: `siren:${legalUnit.siren}` })}
        prefetch={false}>{legalUnit.name}</Link></p>
      <dl className="metadata">
        <div><dt>SIREN</dt><dd>{legalUnit.siren}</dd></div>
        {serviceSiret && <div><dt>SIRET du service</dt><dd>{serviceSiret}</dd></div>}
        {!isService && identifierProof.usageName && <div className="metadata-full">
          <dt>Nom d’usage au registre HATVP</dt><dd style={{ whiteSpace: "pre-wrap" }}>{identifierProof.usageName}</dd>
        </div>}
      </dl>
      <EvidenceList sources={[identifierEvidence]} label={isService ? "Identifiant attesté par la DILA" : "Identifiant déclaré à la HATVP"} />
      <EvidenceList sources={[evidence]} label="Vérification dans l’Annuaire des entreprises" />
    </section>
  );
}
