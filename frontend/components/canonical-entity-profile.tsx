import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { ProfileHeader, Timeline } from "@/components/profile";
import { entityPath, type Kind, sourcePath, withQuery } from "@/lib/api";
import { canonicalEvidence, canonicalPosition, canonicalReference, type CanonicalEntity, readCanonicalChronology, readCanonicalEntity, readCanonicalPositions } from "@/lib/canonical-graph";
import { readCanonicalIdentity } from "@/lib/canonical-identity";
import { formatInterestQuantity, interestEvidence, readCanonicalInterests, type CanonicalInterest } from "@/lib/canonical-interests";
import { readOrganizationLegalUnit } from "@/lib/canonical-legal-units";
import { formatCivilDate } from "@/lib/format";

export const declaredInterestsTitle = "Participations financières déclarées";
export const declaredInterestsDescription = "Ces participations financières directes figurent dans les déclarations d’intérêts publiées par la HATVP. Le nom de chaque émetteur est repris tel que l’a indiqué le déclarant.";

export function DeclaredInterests({ items }: { items: CanonicalInterest[] }) {
  return (
    <ul className="timeline">
      {items.map((item) => (
        <li key={item.evidenceId}>
          <h3>{item.title}</h3>
          {(item.filedValue || item.capitalPercentage != null || item.shareCount != null || item.valuationEuro != null) && (
            <dl className="position-dates">
              {item.filedValue && <div><dt>Date de dépôt</dt><dd>{formatCivilDate(item.filedValue)}</dd></div>}
              {item.capitalPercentage != null && <div><dt>Part du capital</dt><dd>{formatInterestQuantity(item.capitalPercentage)} %</dd></div>}
              {item.shareCount != null && <div><dt>Nombre de parts</dt><dd>{formatInterestQuantity(item.shareCount)}</dd></div>}
              {item.valuationEuro != null && <div><dt>Valeur déclarée</dt><dd>{formatInterestQuantity(item.valuationEuro)} €</dd></div>}
            </dl>
          )}
          <EvidenceList sources={[interestEvidence(item)]} />
        </li>
      ))}
    </ul>
  );
}

export async function CanonicalPositionsPage({ id, kind, after }: { id: string; kind: Kind; after?: string }) {
  const [entity, page] = await Promise.all([readCanonicalEntity(id), readCanonicalChronology(id, after)]);
  if (!entity || entity.kind !== kind || !page) notFound();
  const url = entityPath(entity);
  const path = `${url}/${kind === "person" ? "carriere" : "fonctions"}`;

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={url}>{entity.name}</Link>
      <header className="page-heading">
        <h1>{kind === "person" ? "Chronologie des fonctions" : "Fonctions documentées"}</h1>
      </header>
      {after && page.items.length === 0
        ? <Empty>Aucune fonction sur cette page.</Empty>
        : <Timeline positions={page.items.map((position) => canonicalPosition(position, kind === "person" ? "fact" : "observation"))}
            entity={entity} preserveOrder />}
      {(after || page.next) && <nav className="filters" aria-label="Pages des fonctions">
        {after && <Link className="filter" href={path}>Premières fonctions</Link>}
        {page.next && <Link className="filter" href={withQuery(path, { after: page.next })}>Fonctions suivantes</Link>}
      </nav>}
    </div>
  );
}

export async function CanonicalEntityProfile({ entity, after }: { entity: CanonicalEntity; after?: string }) {
  const identityState = entity.kind === "person" ? entity.identityState : null;
  const [page, identity, interests, registration] = await Promise.all([
    readCanonicalPositions(entity.id, after).catch(() => null),
    identityState === "corroborated" ? readCanonicalIdentity(entity.id).catch(() => null) : null,
    entity.kind === "person" ? readCanonicalInterests(entity.id, undefined, 3).catch(() => null) : null,
    entity.kind === "organization" && (entity.source === "dila" || entity.source === "entreprises" || entity.source === "lobbying")
      ? readOrganizationLegalUnit(entity).catch(() => null) : null,
  ]);
  const interestItems = interests?.items ?? [];
  const showIdentity = identityState === "corroborated" || identityState === "provisional";
  const url = entityPath(entity);
  const positions = page?.items.map((position) => canonicalPosition(position, entity.kind === "person" ? "fact" : "observation")) ?? [];
  const legalUnit = registration?.legalUnit;
  const serviceSirets = registration?.identifierProof.registryIdentifiers.filter((key) => key.startsWith("siret:")) ?? [];
  const registryUsageName = entity.source === "lobbying" ? registration?.identifierProof.usageName : null;
  const serviceSiret = serviceSirets.length === 1 ? serviceSirets[0].slice(6) : null;
  const registryReference = legalUnit && legalUnit.entityId !== entity.id
    ? canonicalReference(legalUnit.proof, "entity") : undefined;

  return (
    <div className="frame standard-page">
      <ProfileHeader entity={entity} />
      <nav className="filters" aria-label="Données de la fiche">
        {entity.kind === "person" ? <>
          <Link className="filter" href={`${url}/carriere`}>Chronologie</Link>
          <Link className="filter" href={`${url}/decisions`}>Décisions officielles</Link>
          <Link className="filter" href={`${url}/collaborations`}>Collaborations parlementaires</Link>
          <Link className="filter" href={`${url}/collaborations-declarees`}>Collaborations déclarées</Link>
          {interestItems.length > 0 && <Link className="filter" href={`${url}/interets`}>{declaredInterestsTitle}</Link>}
          <Link className="filter" href={`${url}/votes`}>Votes</Link>
          <Link className="filter" href={`${url}/amendements`}>Amendements</Link>
        </> : <>
          <Link className="filter" href={`${url}/fonctions`}>Toutes les fonctions</Link>
          {entity.source === "lobbying" && <Link className="filter" href={`${url}/lobbying`}>Représentation d’intérêts</Link>}
          <Link className="filter" href={`${url}/marches`}>Marchés publics</Link>
          <Link className="filter" href={withQuery("/recherche", { career: "institutional", organizationId: entity.id })}>Parcours institutionnels liés à cette organisation</Link>
        </>}
      </nav>
      <div className="profile-columns">
        <div>
          <section className="profile-section profile-primary">
            <h2>Fonctions documentées</h2>
            {page ? <Timeline positions={positions} entity={entity} /> : <Empty>Fonctions indisponibles.</Empty>}
            {(after || page?.next != null) && <nav className="filters" aria-label="Pages des fonctions">
              {after && <Link className="filter" href={url}>Premières fonctions</Link>}
              {page?.next != null && <Link className="filter" href={withQuery(url, { after: page.next })}>Fonctions suivantes</Link>}
            </nav>}
          </section>
          {interestItems.length > 0 && <section className="profile-section">
            <h2>{declaredInterestsTitle}</h2>
            <p>{declaredInterestsDescription}</p>
            <DeclaredInterests items={interestItems} />
            <Link className="text-link" href={`${url}/interets`}>Voir toutes les participations déclarées</Link>
          </section>}
        </div>
        <aside className="profile-sidebar">
          <h2>{showIdentity ? "Identité professionnelle" : "Source de la fiche"}</h2>
          {showIdentity && <dl className="metadata">
            <div className="metadata-full">
              <dt>État du rapprochement</dt>
              <dd>{identityState === "corroborated" ? "Identité corroborée" : "Identité provisoire"}</dd>
            </div>
          </dl>}
          <EvidenceList sources={[canonicalEvidence(entity)]} label={`Voir la source · ${entity.producer}`} />
          {identity?.map((link) => <EvidenceList key={link.key} sources={link.sources} label={link.label} />)}
          {identityState === "corroborated" && !identity?.length && <p className="muted note">Pièces du rapprochement indisponibles.</p>}
          {showIdentity && <p className="note"><Link className="text-link" href="/methode#identites">Règles de rapprochement</Link></p>}
          {legalUnit && <>
            <h3>Unité légale</h3>
            {legalUnit.entityId !== entity.id && <Link className="text-link" href={entityPath({ kind: "organization", id: legalUnit.entityId })}>{legalUnit.name}</Link>}
            <dl className="metadata">
              <div><dt>SIREN</dt><dd>{legalUnit.siren}</dd></div>
              {registryUsageName && <div><dt>Nom d’usage au registre HATVP</dt><dd style={{ whiteSpace: "pre-wrap" }}>{registryUsageName}</dd></div>}
              {serviceSiret && <div><dt>SIRET du service</dt><dd>{serviceSiret}</dd></div>}
              {legalUnit.entityId === entity.id && legalUnit.headquartersSiret && <div><dt>SIRET du siège</dt><dd>{legalUnit.headquartersSiret}</dd></div>}
            </dl>
            {registryReference && <Link className="text-link" href={sourcePath(registryReference)}>Vérification dans l’Annuaire des entreprises</Link>}
          </>}
        </aside>
      </div>
    </div>
  );
}
