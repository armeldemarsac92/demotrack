import Link from "next/link";
import { ArrowRight } from "lucide-react";
import { EntityIcon, EntityRows, kindLabels } from "@/components/directory";
import { entityPath, sourcePath } from "@/lib/api";
import { type DirectoryEntity, type NameMatch, type NameMatches } from "@/lib/canonical-directory";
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

type MatchOrigin = Pick<DirectoryEntity, "id" | "nameMatches">;
type MatchEntry = { match: NameMatch; rows: number[] };

function MatchPanel({ origins, profile = false }: { origins: MatchOrigin[]; profile?: boolean }) {
  const members = new Set(origins.map((entity) => entity.id));
  const matches = new Map<string, MatchEntry>();
  const overflowing: number[] = [];

  origins.forEach((entity, index) => {
    if (entity.nameMatches?.overflow) {
      overflowing.push(index + 1);
      return;
    }
    for (const match of entity.nameMatches?.items ?? []) {
      if (members.has(match.id)) continue;
      const entry = matches.get(match.id) ?? { match, rows: [] as number[] };
      entry.rows.push(index + 1);
      matches.set(match.id, entry);
    }
  });

  if (!matches.size && !overflowing.length) return null;
  const grouped = origins.length > 1;
  const heading = matches.size === 1 ? "1 piste à vérifier" : `${matches.size} pistes à vérifier`;
  const content = <>
    {!!overflowing.length && <p className="note">
      {grouped && `${overflowing.length === 1 ? "Fiche" : "Fiches"} ${overflowing.join(", ")} · `}
      Trop de correspondances pour les départager.
    </p>}
    {!!matches.size && <ul className={styles.matches}>
      {[...matches.values()].map(({ match, rows }) => <li key={match.id}>
        <p>
          <Link className="text-link" href={entityPath({ kind: "person", id: match.id })} prefetch={false}>{match.name}</Link>
          {" · "}{sourceLabel(match.source)}
          {match.sourceReference && <> · <Link className="text-link" href={sourcePath(match.sourceReference)} prefetch={false}
            aria-label={`Voir la source de ${match.name} (${sourceLabel(match.source)})`}>Voir la source</Link></>}
        </p>
        <p className="note">
          {grouped && `${rows.length === 1 ? "Avec la fiche" : "Avec les fiches"} ${rows.join(", ")} · `}{matchLabels[match.matchKind]}
        </p>
      </li>)}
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
      <summary>{matches.size ? heading : "Correspondances nombreuses"}</summary>
      {content}
    </details>
  );
}

export function PersonNameMatches({ id, matches }: { id: string; matches: NameMatches | null }) {
  return <MatchPanel origins={[{ id, nameMatches: matches }]} profile />;
}

function PersonDirectoryRow({ entity, number }: { entity: DirectoryEntity; number?: number }) {
  return (
    <Link className="entity-row" href={entityPath(entity)} prefetch={false}>
      <span className="entity-icon">
        {number ? <><span className="visually-hidden">Fiche </span>{number}</> : <EntityIcon kind={entity.kind} />}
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
  if (!entities.some((entity) => entity.nameKey || entity.source || entity.nameMatches)) {
    return <EntityRows entities={entities} />;
  }

  const groups: DirectoryEntity[][] = [];
  for (const entity of entities) {
    const previous = groups.at(-1);
    if (entity.nameKey && previous && previous[0].nameKey === entity.nameKey) previous.push(entity);
    else groups.push([entity]);
  }

  return (
    <>
      <p className={`${styles.directoryNote} note`}>Les noms identiques ou proches peuvent appartenir à des personnes différentes. Vérifiez les pièces de chaque fiche.</p>
      <ul className="entity-list">
        {groups.map((group) => <li key={group[0].id}>
          {group.length > 1 ? (
            <details className={styles.group}>
              <summary className={styles.groupLabel}>
                <strong>{group[0].name}</strong>
                <span>{group.length} fiches distinctes sur cette page · même nom après normalisation</span>
              </summary>
              <ul className={styles.groupRows} aria-label="Fiches distinctes portant le même nom normalisé">
                {group.map((entity, index) => <li key={entity.id}><PersonDirectoryRow entity={entity} number={index + 1} /></li>)}
              </ul>
              <MatchPanel origins={group} />
            </details>
          ) : (
            <>
              <PersonDirectoryRow entity={group[0]} />
              <MatchPanel origins={group} />
            </>
          )}
        </li>)}
      </ul>
    </>
  );
}
