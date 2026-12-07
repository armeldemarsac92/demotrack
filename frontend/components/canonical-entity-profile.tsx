import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { ProfileHeader, Timeline } from "@/components/profile";
import { entityPath, type Kind, withQuery } from "@/lib/api";
import { canonicalEvidence, canonicalPosition, type CanonicalEntity, readCanonicalChronology, readCanonicalEntity, readCanonicalPositions } from "@/lib/canonical-graph";
import { readCanonicalIdentity } from "@/lib/canonical-identity";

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
        : <Timeline positions={page.items.map(canonicalPosition)} entity={entity} preserveOrder />}
      {(after || page.next) && <nav className="filters" aria-label="Pages des fonctions">
        {after && <Link className="filter" href={path}>Premières fonctions</Link>}
        {page.next && <Link className="filter" href={withQuery(path, { after: page.next })}>Fonctions suivantes</Link>}
      </nav>}
    </div>
  );
}

export async function CanonicalEntityProfile({ entity, after }: { entity: CanonicalEntity; after?: string }) {
  const identityState = entity.kind === "person" ? entity.identityState : null;
  const [page, identity] = await Promise.all([
    readCanonicalPositions(entity.id, after).catch(() => null),
    identityState === "corroborated" ? readCanonicalIdentity(entity.id).catch(() => null) : null,
  ]);
  const showIdentity = identityState === "corroborated" || identityState === "provisional";
  const url = entityPath(entity);
  const positions = page?.items.map(canonicalPosition) ?? [];

  return (
    <div className="frame standard-page">
      <ProfileHeader entity={entity} />
      <nav className="filters" aria-label="Données de la fiche">
        {entity.kind === "person" ? <>
          <Link className="filter" href={`${url}/carriere`}>Chronologie</Link>
          <Link className="filter" href={`${url}/decisions`}>Décisions officielles</Link>
          <Link className="filter" href={`${url}/collaborations`}>Collaborations parlementaires</Link>
          <Link className="filter" href={`${url}/collaborations-declarees`}>Collaborations déclarées</Link>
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
        <section className="profile-section profile-primary">
          <h2>Fonctions documentées</h2>
          {page ? <Timeline positions={positions} entity={entity} /> : <Empty>Fonctions indisponibles.</Empty>}
          {(after || page?.next != null) && <nav className="filters" aria-label="Pages des fonctions">
            {after && <Link className="filter" href={url}>Premières fonctions</Link>}
            {page?.next != null && <Link className="filter" href={withQuery(url, { after: page.next })}>Fonctions suivantes</Link>}
          </nav>}
        </section>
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
        </aside>
      </div>
    </div>
  );
}
