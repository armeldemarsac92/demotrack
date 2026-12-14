import { ArrowLeft, ArrowUpRight } from "lucide-react";
import { notFound } from "next/navigation";
import Link from "next/link";
import { CanonicalOrganizationFunctions } from "@/components/canonical-organization-functions";
import { EntityIcon, kindLabels } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { Hierarchy, ProfileHeader, Timeline } from "@/components/profile";
import { type CanonicalEntity, entityPath, externalLink, getApi, isCanonicalEntityId, readCanonicalEntity, readEntitySegment, readPositionCursor, type Organization, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const organizationSectorLabels = {
  public: "Public",
  associative: "Associatif",
  international: "International",
  mixed: "Économie mixte",
};

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Organisation" };
  if (isCanonicalEntityId(id)) {
    const organization = await readCanonicalEntity(id).catch(() => null);
    return { title: organization?.kind === "organization" ? organization.name : "Organisation" };
  }
  const organization = await getApi<Organization>(`/api/organizations/${encodeURIComponent(id)}`).catch(() => null);
  return { title: organization?.name || "Organisation" };
}

export default async function OrganizationPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  if (isCanonicalEntityId(id)) {
    const organization = await readCanonicalEntity(id);
    if (organization?.kind !== "organization") notFound();
    return <CanonicalOrganizationProfile organization={organization} after={readPositionCursor(await searchParams)} />;
  }
  const organization = await getApi<Organization>(`/api/organizations/${encodeURIComponent(id)}`);
  if (!organization) notFound();

  const website = externalLink(organization.website);
  const identity = organization.legalIdentity;
  return (
    <div className="frame standard-page">
      <ProfileHeader entity={organization} />
      <div className="profile-columns">
        <div className="profile-primary">
          <section className="profile-section">
            <h2>Présentation</h2>
            <p>{organization.mission || "Missions non renseignées dans les données disponibles."}</p>
            {(organization.acronym || organization.siren || organization.siret || organization.municipalityCode || website || Boolean(organization.formerNames?.length)) && (
              <dl className="metadata">
                {organization.acronym && <div><dt>Sigle</dt><dd>{organization.acronym}</dd></div>}
                {organization.siren && <div><dt>SIREN</dt><dd>{organization.siren}</dd></div>}
                {organization.siret && <div><dt>SIRET</dt><dd>{organization.siret}</dd></div>}
                {organization.municipalityCode && <div><dt>Code commune dans la déclaration HATVP</dt><dd>{organization.municipalityCode}</dd></div>}
                {website && <div className="metadata-full"><dt>Site officiel</dt><dd><a className="text-link" href={website}>{website} <ArrowUpRight size={16} aria-hidden="true" /></a></dd></div>}
                {Boolean(organization.formerNames?.length) && <div className="metadata-full"><dt>Anciennes dénominations</dt><dd>{organization.formerNames?.join(" · ")}</dd></div>}
              </dl>
            )}
            <EvidenceList sources={organization.sources} label="Références de l’organisation" />
            <nav className="filters" aria-label="Activités documentées">
              {(organization.siren || organization.siret) && <Link className="filter" href={`${entityPath(organization)}/marches`}>Marchés publics</Link>}
              {organization.id.startsWith("lobbying:") && <Link className="filter" href={`${entityPath(organization)}/lobbying`}>Représentation d’intérêts</Link>}
              {organization.lobbyingOrganization && <Link className="filter" href={`${entityPath(organization.lobbyingOrganization)}/lobbying`}>Représentation d’intérêts de l’unité légale</Link>}
            </nav>
          </section>
          {identity && <section className="profile-section">
            <h2>Identité juridique</h2>
            <dl className="metadata">
              <div><dt>Dénomination</dt><dd>{identity.name}</dd></div>
              <div><dt>Catégorie juridique</dt><dd>{identity.legalForm}</dd></div>
              {identity.organizationSector && <div><dt>Secteur de l’unité légale</dt><dd>{organizationSectorLabels[identity.organizationSector]}</dd></div>}
              {identity.activityCode && <div><dt>Activité principale</dt><dd>{identity.activityCode}</dd></div>}
              <div><dt>État administratif</dt><dd>{identity.administrativeStatus === "A" ? "Active" : "Cessée"}</dd></div>
              {identity.createdAt && <div><dt>Création</dt><dd>{formatDate(identity.createdAt)}</dd></div>}
              {identity.closedAt && <div><dt>Fermeture</dt><dd>{formatDate(identity.closedAt)}</dd></div>}
              {identity.headquartersSiret && <div><dt>SIRET du siège</dt><dd>{identity.headquartersSiret}</dd></div>}
            </dl>
            <EvidenceList sources={identity.sources} />
          </section>}
          <section className="profile-section">
            <h2>Fonctions documentées</h2>
            <p><Link className="text-link" href={`${entityPath(organization)}/fonctions`}>Voir toutes les fonctions documentées</Link></p>
            <Link className="text-link" href={withQuery("/recherche", { career: "mixed", organizationId: organization.id })}>
              Voir les parcours public et privé liés à cette organisation
            </Link>
            <Timeline positions={organization.positions} entity={organization} />
          </section>
        </div>
        <aside className="profile-sidebar" aria-labelledby="hierarchie">
          <h2 id="hierarchie">Place dans l’annuaire</h2>
          <h3>Au niveau supérieur</h3>
          <Hierarchy related={organization.parents} empty="Aucun niveau supérieur documenté." />
          <h3>Au niveau inférieur</h3>
          <Hierarchy related={organization.children} empty="Aucun niveau inférieur documenté." />
        </aside>
      </div>
    </div>
  );
}

function CanonicalOrganizationProfile({ organization, after }: { organization: CanonicalEntity; after?: string }) {
  const path = entityPath(organization);
  const documentUrl = externalLink(organization.documentUrl);

  return (
    <div className="frame standard-page">
      <Link className="back-link" href="/annuaire"><ArrowLeft size={17} aria-hidden="true" /> L’annuaire</Link>
      <header className="page-heading profile-heading">
        <div>
          <div className="overline"><EntityIcon kind="organization" /> {kindLabels.organization}</div>
          <h1>{organization.name}</h1>
          {organization.subtitle && <p>{organization.subtitle}</p>}
        </div>
      </header>
      <div className="profile-columns">
        <section className="profile-section profile-primary">
          <h2>Fonctions documentées</h2>
          <p><Link className="text-link" href={`${path}/fonctions`} prefetch={false}>Voir toutes les fonctions documentées</Link></p>
          <CanonicalOrganizationFunctions id={organization.id} path={path} after={after} />
        </section>
        <aside className="profile-sidebar">
          <h2>Source de la fiche</h2>
          <h3>{documentUrl ? <a className="text-link" href={documentUrl}>{organization.document} <ArrowUpRight size={16} aria-hidden="true" /></a> : organization.document}</h3>
          <dl className="metadata">
            <div><dt>Producteur</dt><dd>{organization.producer}</dd></div>
            {organization.observedOn && <div><dt>Observation</dt><dd>{formatDate(organization.observedOn)}</dd></div>}
            {organization.documentVersion && <div><dt>Version</dt><dd>{organization.documentVersion}</dd></div>}
            {organization.license && <div><dt>Licence</dt><dd>{organization.license}</dd></div>}
            {organization.locator && <div className="metadata-full"><dt>Localisation dans le document</dt><dd>{organization.locator}</dd></div>}
          </dl>
        </aside>
      </div>
    </div>
  );
}
