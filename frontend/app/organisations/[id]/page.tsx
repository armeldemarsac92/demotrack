import { ArrowUpRight } from "lucide-react";
import { notFound } from "next/navigation";
import Link from "next/link";
import { cache, type ReactNode } from "react";
import { CanonicalFunctions } from "@/components/canonical-functions";
import { CanonicalHierarchy } from "@/components/canonical-hierarchy";
import { EvidenceList } from "@/components/evidence";
import { CanonicalProfileSource, Hierarchy, ProfileHeader, Timeline } from "@/components/profile";
import { type CanonicalEntity, entityPath, externalLink, getApi, isCanonicalEntityId, readCanonicalEntity, readEntitySegment, readParam, readPositionCursor, type Organization, type Query, withQuery } from "@/lib/api";
import { readCanonicalDirectory } from "@/lib/canonical-directory";
import { canonicalCursor } from "@/lib/canonical-graph";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const organizationSectorLabels = {
  public: "Public",
  associative: "Associatif",
  international: "International",
  mixed: "Économie mixte",
};

const readOrganization = cache(async (id: string) => {
  if (isCanonicalEntityId(id)) {
    const organization = await readCanonicalEntity(id);
    if (organization) return organization.kind === "organization" ? { canonical: organization } : null;
    const directory = await readCanonicalDirectory("organization", "roots", 1).catch(() => undefined);
    if (directory !== null) return null;
  }
  const organization = await getApi<Organization>(`/api/organizations/${encodeURIComponent(id)}`);
  return organization ? { legacy: organization } : null;
});

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Organisation" };
  const result = await readOrganization(id).catch(() => null);
  return { title: result?.canonical?.name ?? result?.legacy?.name ?? "Organisation" };
}

export default async function OrganizationPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const result = await readOrganization(id);
  if (!result) notFound();
  if (result.canonical) {
    const query = await searchParams;
    return <CanonicalOrganizationProfile organization={result.canonical} after={readPositionCursor(query)}
      hierarchyAfter={canonicalCursor(readParam(query, "hierarchyAfter"))} />;
  }

  const organization = result.legacy;
  const identity = organization.legalIdentity;
  return (
    <div className="frame standard-page">
      <ProfileHeader entity={organization} />
      <div className="profile-columns">
        <div className="profile-primary">
          <OrganizationPresentation organization={organization}>
            <EvidenceList sources={organization.sources} label="Références de l’organisation" />
            <nav className="filters" aria-label="Activités documentées">
              {(organization.siren || organization.siret) && <Link className="filter" href={`${entityPath(organization)}/marches`}>Marchés publics</Link>}
              {organization.id.startsWith("lobbying:") && <Link className="filter" href={`${entityPath(organization)}/lobbying`}>Représentation d’intérêts</Link>}
              {organization.lobbyingOrganization && <Link className="filter" href={`${entityPath(organization.lobbyingOrganization)}/lobbying`}>Représentation d’intérêts de l’unité légale</Link>}
            </nav>
          </OrganizationPresentation>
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

type Presentation = Pick<Organization, "mission" | "acronym" | "siren" | "siret" | "municipalityCode" | "website" | "formerNames">;

function OrganizationPresentation({ organization, typeLabel, children }: {
  organization: Presentation;
  typeLabel?: string | null;
  children?: ReactNode;
}) {
  const { mission, acronym, siren, siret, municipalityCode, formerNames } = organization;
  const website = externalLink(organization.website);

  return (
    <section className="profile-section">
      <h2>Présentation</h2>
      <p>{mission || "Missions non renseignées dans les données disponibles."}</p>
      {(typeLabel || acronym || siren || siret || municipalityCode || website || Boolean(formerNames?.length)) && (
        <dl className="metadata">
          {typeLabel && <div><dt>Type d’organisme</dt><dd>{typeLabel}</dd></div>}
          {acronym && <div><dt>Sigle</dt><dd>{acronym}</dd></div>}
          {siren && <div><dt>SIREN</dt><dd>{siren}</dd></div>}
          {siret && <div><dt>SIRET</dt><dd>{siret}</dd></div>}
          {municipalityCode && <div><dt>Code commune dans la déclaration HATVP</dt><dd>{municipalityCode}</dd></div>}
          {website && <div className="metadata-full"><dt>Site officiel</dt><dd><a className="text-link" href={website}>{website} <ArrowUpRight size={16} aria-hidden="true" /></a></dd></div>}
          {Boolean(formerNames?.length) && <div className="metadata-full"><dt>Anciennes dénominations</dt><dd>{formerNames?.join(" · ")}</dd></div>}
        </dl>
      )}
      {children}
    </section>
  );
}

function CanonicalOrganizationProfile({ organization, after, hierarchyAfter }: { organization: CanonicalEntity; after?: string; hierarchyAfter?: number }) {
  const path = entityPath(organization);
  const identifiers = organization.registryIdentifiers ?? [];
  const siren = identifiers.filter((value) => value.startsWith("siren:")).map((value) => value.slice(6)).join(" · ");
  const siret = identifiers.filter((value) => value.startsWith("siret:")).map((value) => value.slice(6)).join(" · ");
  const typeLabel = organization.organizationKind === "directory_group" ? "Rubrique de l’annuaire" : organization.originalType;

  return (
    <div className="frame standard-page">
      <ProfileHeader entity={organization} />
      <div className="profile-columns">
        <div className="profile-primary">
          <OrganizationPresentation organization={{ ...organization, siren, siret }} typeLabel={typeLabel} />
          <section className="profile-section">
            <h2>Fonctions documentées</h2>
            <p><Link className="text-link" href={`${path}/fonctions`} prefetch={false}>Voir toutes les fonctions documentées</Link></p>
            <CanonicalFunctions id={organization.id} path={path} after={after} query={{ hierarchyAfter }} />
          </section>
        </div>
        <div>
          <CanonicalProfileSource entity={organization} />
          <CanonicalHierarchy id={organization.id} after={hierarchyAfter} positionsAfter={after} />
        </div>
      </div>
    </div>
  );
}
