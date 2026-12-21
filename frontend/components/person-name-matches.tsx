import Link from "next/link";
import { ArrowRight } from "lucide-react";
import { EntityIcon, EntityRows, kindLabels } from "@/components/directory";
import { entityPath, sourcePath } from "@/lib/api";
import { type DirectoryEntity, type NameMatch, type NameMatches, type NameWitness } from "@/lib/canonical-directory";
import { documentarySourceLabels } from "@/lib/source-evidence";
import styles from "./person-name-matches.module.css";

const sourceLabels: Record<string, string> = {
  ...documentarySourceLabels,
  dila: "Annuaire de l’État",
  jorf: "Journal officiel",
  assemblee: "Assemblée nationale",
  "assemblee-archives": "Archives de l’Assemblée nationale",
  hatvp: "Déclarations HATVP",
  senat: "Sénat",
  "documented-transitions": "Parcours professionnels documentés",
};

const matchLabels: Record<NameMatch["matchKind"], string> = {
  normalized: "Même nom après normalisation",
  inverted: "Mêmes éléments dans un ordre différent",
  joined: "Séparation différente des éléments du nom",
  additional: "Un ou plusieurs éléments intermédiaires en plus ou en moins",
  edit: "Une lettre différente, manquante ou en plus, ou deux lettres voisines interverties",
};

function sourceLabel(source: string) {
  return sourceLabels[source] ?? source;
}

function SourceLink({ name, source, reference }: { name: string; source: string; reference: string | null }) {
  if (!reference) return null;
  return <> · <Link className="text-link" href={sourcePath(reference)} prefetch={false}
    aria-label={`Voir la source de ${name} (${sourceLabel(source)})`}>Voir la source</Link></>;
}

function WitnessCitation({ witness, label, sameReference = false }: { witness: NameWitness; label: string; sameReference?: boolean }) {
  return <>{label} « {witness.name} » · {sourceLabel(witness.source)}
    {sameReference ? " · Même pièce que la piste" : <SourceLink name={witness.name} source={witness.source} reference={witness.sourceReference} />}</>;
}

function MatchPanel({ id, matches, profile = false }: { id: string; matches: NameMatches | null | undefined; profile?: boolean }) {
  const overflow = matches?.overflow ?? false;
  const items = overflow ? [] : (matches?.items ?? []).filter((match) => match.id !== id);
  if (!items.length && !overflow) return null;

  const heading = items.length === 1 ? "1 piste à vérifier" : `${items.length} pistes à vérifier`;
  const content = <>
    {overflow && <p className="note">Trop de correspondances pour les départager.</p>}
    {!!items.length && <ul className={styles.matches}>
      {items.map((match) => {
        const reference = match.targetWitness?.sourceReference ?? match.sourceReference;
        return <li key={match.id}>
          <p>
            <Link className="text-link" href={entityPath({ kind: "person", id: match.id })} prefetch={false}>{match.name}</Link>
            {" · "}{sourceLabel(match.source)}
            {!match.targetWitness && <SourceLink name={match.name} source={match.source} reference={match.sourceReference} />}
          </p>
          {match.targetWitness && <p className="note">
            <WitnessCitation witness={match.targetWitness} label="Graphie associée à la piste" />
          </p>}
          <p className="note">
            {matchLabels[match.matchKind]}
            {match.ownerWitness && <><br />
              <WitnessCitation witness={match.ownerWitness}
                label="Graphie associée à la fiche de départ"
                sameReference={match.ownerWitness.sourceReference === reference} />
            </>}
          </p>
        </li>;
      })}
    </ul>}
  </>;

  if (profile) return (
    <aside className="profile-sidebar" aria-labelledby="pistes-nominatives">
      <h2 id="pistes-nominatives">Pistes nominatives à vérifier</h2>
      <p className={`${styles.profileNote} note`}>Une ressemblance de nom peut signaler un homonyme. Vérifiez les pièces de chaque fiche.</p>
      {content}
    </aside>
  );

  return (
    <details className={styles.directoryMatches}>
      <summary>{items.length ? heading : "Correspondances nombreuses"}</summary>
      {content}
    </details>
  );
}

export function PersonNameMatches({ id, matches }: { id: string; matches: NameMatches | null }) {
  return <MatchPanel id={id} matches={matches} profile />;
}

function PersonDirectoryRow({ entity }: { entity: DirectoryEntity }) {
  return (
    <Link className="entity-row" href={entityPath(entity)} prefetch={false}>
      <span className="entity-icon">
        <EntityIcon kind={entity.kind} />
      </span>
      <span className="entity-text">
        <strong>{entity.name}</strong>
        <span>{entity.subtitle || kindLabels[entity.kind]}</span>
        {entity.source && <span>{sourceLabel(entity.source)}</span>}
      </span>
      <ArrowRight size={18} aria-hidden="true" />
    </Link>
  );
}

export function PersonDirectoryRows({ entities }: { entities: DirectoryEntity[] }) {
  if (!entities.some((entity) => entity.source || entity.nameMatches)) {
    return <EntityRows entities={entities} />;
  }

  return (
    <>
      <p className={`${styles.directoryNote} note`}>Les noms identiques ou proches peuvent appartenir à des personnes différentes. Vérifiez les pièces de chaque fiche.</p>
      <ul className="entity-list">
        {entities.map((entity) => <li key={entity.id}>
          <PersonDirectoryRow entity={entity} />
          <MatchPanel id={entity.id} matches={entity.nameMatches} />
        </li>)}
      </ul>
    </>
  );
}
