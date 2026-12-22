import { ArrowUpRight } from "lucide-react";
import { notFound } from "next/navigation";
import Link from "next/link";
import { type ReactNode } from "react";
import { CanonicalFunctions } from "@/components/canonical-functions";
import { CanonicalHierarchy } from "@/components/canonical-hierarchy";
import { EvidenceList } from "@/components/evidence";
import { LegalIdentitySection, LegalUnitIdentity, OrganizationLegalRegistration } from "@/components/legal-unit";
import { OrganizationRegistrationIdentity } from "@/components/organization-registration";
import { CanonicalProfileSource, Hierarchy, ProfileHeader, Timeline } from "@/components/profile";
import { type CanonicalEntity, type Entity, entityPath, externalLink, getApi, readEntitySegment, readParam, readPositionCursor, type Organization, type Query, withQuery } from "@/lib/api";
import { canonicalCursor } from "@/lib/canonical-graph";
import { organizationSiren, readLegalUnitProfile, readOrganizationLegalUnit } from "@/lib/canonical-legal-units";
import { readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Organisation" };
  const siren = organizationSiren(id);
  if (siren) {
    const result = await readLegalUnitProfile(siren).catch(() => null);
    return { title: result?.legalUnit.name ?? "Unité légale" };
  }
  const result = await readProfileEntity(id, "organization").catch(() => null);
  return { title: result?.canonical?.name ?? result?.legacy?.name ?? "Organisation" };
}

export default async function OrganizationPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const siren = organizationSiren(id);
  if (siren) {
    const result = await readLegalUnitProfile(siren);
    if (!result) notFound();
    return (
      <div className="frame standard-page narrow">
        <Link className="back-link" href="/annuaire">L’annuaire</Link>
        <header className="page-heading">
          <div className="overline">Unité légale</div>
          <h1>{result.legalUnit.name}</h1>
        </header>
        <LegalUnitIdentity {...result} />
        <OrganizationActivities marketPath={entityPath({ kind: "organization", id: result.legalUnit.entityId })}
          lobbyingOrganizations={result.legalUnit.lobbyingOrganizations} />
        <OrganizationCareerLinks id={result.legalUnit.entityId} />
      </div>
    );
  }
  const result = await readProfileEntity(id, "organization");
  if (!result) notFound();
  if (result.canonical) {
    const query = await searchParams;
    return <CanonicalOrganizationProfile organization={result.canonical} after={readPositionCursor(query)}
      hierarchyAfter={canonicalCursor(readParam(query, "hierarchyAfter"))} />;
  }

  const organization = result.legacy;
  const identity = organization.legalIdentity;
  const lobbyingOrganizations = organization.lobbyingOrganizations ?? (organization.lobbyingOrganization ? [organization.lobbyingOrganization] : []);
  const isHistoricalDeclarant = organization.id.startsWith("lobbying:") || organization.id.startsWith("canonical:organization:lobbying:");
  const declarant = isHistoricalDeclarant
    ? await getApi<{ organization: Pick<Entity, "id" | "name"> }>(withQuery(
      `/api/canonical/entities/${encodeURIComponent(organization.id)}/lobbying`, { limit: 1 },
    )).catch(() => null) : null;
  const directLobbyist = isHistoricalDeclarant
    ? { id: declarant?.organization.id ?? organization.id, name: declarant?.organization.name ?? organization.name, kind: "organization" as const }
    : null;
  return (
    <div className="frame standard-page">
      <ProfileHeader entity={organization} />
      <div className="profile-columns">
        <div className="profile-primary">
          <OrganizationPresentation organization={organization}>
            <EvidenceList sources={organization.sources} label="Références de l’organisation" />
            <HistoricalLegalUnitLink id={organization.id} />
            <nav className="filters" aria-label="Activités documentées">
              {(organization.siren || organization.siret || organization.sources.some(source => source.nature === "procurement-identifier")) && <Link className="filter" href={`${entityPath(organization)}/marches`}>Marchés publics</Link>}
              {directLobbyist && !lobbyingOrganizations.some(entry => entry.id === directLobbyist.id) && <LobbyingLinks organizations={[directLobbyist]} />}
              <LobbyingLinks organizations={lobbyingOrganizations} legalUnit />
            </nav>
          </OrganizationPresentation>
          {identity && <LegalIdentitySection identity={identity} />}
          {organization.canonicalId && <OrganizationRegistrationIdentity id={organization.canonicalId} />}
          <section className="profile-section">
            <h2>Fonctions documentées</h2>
            <p><Link className="text-link" href={`${entityPath(organization)}/fonctions`}>Voir toutes les fonctions documentées</Link></p>
            <OrganizationCareerLinks id={organization.id} />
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

type Presentation = Pick<Organization, "mission" | "acronym" | "siren" | "siret" | "municipalityCode" | "website" | "formerNames" | "lobbyingCategories" | "sectors">
  & Pick<CanonicalEntity, "usageName">;

function OrganizationPresentation({ organization, typeLabel, children }: {
  organization: Presentation;
  typeLabel?: string | null;
  children?: ReactNode;
}) {
  const { mission, acronym, siren, siret, municipalityCode, formerNames, usageName, lobbyingCategories, sectors } = organization;
  const website = externalLink(organization.website);

  return (
    <section className="profile-section">
      <h2>Présentation</h2>
      <p>{mission || "Missions non renseignées dans les données disponibles."}</p>
      {(typeLabel || acronym || siren || siret || municipalityCode || website || usageName
        || !!formerNames?.length || !!lobbyingCategories?.length || !!sectors?.length) && (
        <dl className="metadata">
          {typeLabel && <div><dt>Type d’organisme</dt><dd>{typeLabel}</dd></div>}
          {acronym && <div><dt>Sigle</dt><dd>{acronym}</dd></div>}
          {siren && <div><dt>SIREN</dt><dd>{siren}</dd></div>}
          {siret && <div><dt>SIRET</dt><dd>{siret}</dd></div>}
          {municipalityCode && <div><dt>Code commune dans la déclaration HATVP</dt><dd>{municipalityCode}</dd></div>}
          {usageName && <div className="metadata-full"><dt>Nom d’usage au registre HATVP</dt><dd style={{ whiteSpace: "pre-wrap" }}>{usageName}</dd></div>}
          {!!lobbyingCategories?.length && <div className="metadata-full"><dt>Catégories déclarées à la HATVP</dt><dd>{lobbyingCategories.join(" · ")}</dd></div>}
          {!!sectors?.length && <div className="metadata-full"><dt>Secteurs déclarés à la HATVP</dt><dd>{sectors.join(" · ")}</dd></div>}
          {website && <div className="metadata-full"><dt>Site officiel</dt><dd><a className="text-link" href={website}>{website} <ArrowUpRight size={16} aria-hidden="true" /></a></dd></div>}
          {Boolean(formerNames?.length) && <div className="metadata-full"><dt>Anciennes dénominations</dt><dd>{formerNames?.join(" · ")}</dd></div>}
        </dl>
      )}
      {children}
    </section>
  );
}

async function HistoricalLegalUnitLink({ id }: { id: string }) {
  if (!id.startsWith("dila:org:") && !id.startsWith("lobbying:org:")) return null;
  const profile = await readProfileEntity(id, "organization", "canonical").catch(() => null);
  const organization = profile?.canonical;
  if (!organization) return null;
  const registration = await readOrganizationLegalUnit(organization).catch(() => null);
  if (!registration) return null;
  return <p><Link className="text-link" href={`${entityPath(organization)}#unite-legale`} prefetch={false}>
    {registration.identifierProof.relation === "registration" ? "Vérifier le rattachement à l’unité légale" : "Vérifier l’identité juridique"}
  </Link></p>;
}

function LobbyingLinks({ organizations, legalUnit = false }: { organizations: Entity[]; legalUnit?: boolean }) {
  return organizations.map(organization => <Link key={organization.id} className="filter" href={`${entityPath(organization)}/lobbying`} prefetch={false}>
    Représentation d’intérêts{legalUnit ? " de l’unité légale" : ""}{(legalUnit || organizations.length > 1) && ` · ${organization.name}`}
  </Link>);
}

function OrganizationActivities({ marketPath, lobbyingOrganizations = [] }: {
  marketPath: string;
  lobbyingOrganizations?: Entity[];
}) {
  return <nav className="filters" aria-label="Activités documentées">
    <Link className="filter" href={`${marketPath}/marches`} prefetch={false}>Marchés publics</Link>
    <LobbyingLinks organizations={lobbyingOrganizations} />
  </nav>;
}

function OrganizationCareerLinks({ id }: { id: string }) {
  return <nav className="filters" aria-label="Parcours liés à cette organisation">
    <Link className="filter" href={withQuery("/recherche", { career: "mixed", organizationId: id })} prefetch={false}>
      Voir les parcours public et privé liés à cette organisation
    </Link>
    <Link className="filter" href={withQuery("/recherche", { career: "institutional", organizationId: id })} prefetch={false}>
      Voir les parcours institutionnels liés à cette organisation
    </Link>
  </nav>;
}

async function CanonicalOrganizationProfile({ organization, after, hierarchyAfter }: { organization: CanonicalEntity; after?: string; hierarchyAfter?: number }) {
  const path = entityPath(organization);
  const registration = await readOrganizationLegalUnit(organization).catch(() => null);
  const registrants = registration?.legalUnit.lobbyingOrganizations;
  let lobbyingOrganizations: Entity[] = [];
  if (registration?.identifierProof.relation === "register") {
    lobbyingOrganizations = registrants ?? [];
  } else if (registration?.identifierProof.relation === "identity" && registrants) {
    lobbyingOrganizations = registrants.filter(entry => entry.id === organization.id);
  } else if (organization.organizationKind === "registered_interest_organization") {
    lobbyingOrganizations = [organization];
  }
  const identifiers = organization.registryIdentifiers ?? [];
  const acronym = registration?.identifierProof.relation === "register" && registration.legalUnit.acronym
    ? null : organization.acronym;
  const siren = !registration ? identifiers.filter((value) => value.startsWith("siren:")).map((value) => value.slice(6)).join(" · ") : null;
  const siret = !registration ? identifiers.filter((value) => value.startsWith("siret:")).map((value) => value.slice(6)).join(" · ") : null;
  const typeLabel = organization.organizationKind === "directory_group" ? "Rubrique de l’annuaire" : organization.originalType;
  const usageName = organization.usageName ?? (registration?.identifierProof.relation === "identity" ? registration.identifierProof.usageName : null);

  return (
    <div className="frame standard-page">
      <ProfileHeader entity={organization} />
      <div className="profile-columns">
        <div className="profile-primary">
          <OrganizationPresentation organization={{ ...organization, acronym, siren, siret, usageName }} typeLabel={typeLabel}>
            <OrganizationActivities marketPath={path} lobbyingOrganizations={lobbyingOrganizations} />
          </OrganizationPresentation>
          {registration && <OrganizationLegalRegistration registration={registration} />}
          <OrganizationRegistrationIdentity id={organization.id} />
          <section className="profile-section">
            <h2>Fonctions documentées</h2>
            <p><Link className="text-link" href={`${path}/fonctions`} prefetch={false}>Voir toutes les fonctions documentées</Link></p>
            <OrganizationCareerLinks id={organization.id} />
            <CanonicalFunctions entity={organization} path={path} after={after} query={{ hierarchyAfter }} />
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
