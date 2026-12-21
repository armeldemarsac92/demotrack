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

type MatchOrigin = Pick<DirectoryEntity, "id" | "nameMatches">;
type Comparison = { match: NameMatch; rows: number[] };
type TargetProof = { match: NameMatch; comparisons: Comparison[] };
type MatchEntry = { match: NameMatch; proofs: TargetProof[] };

function sameWitness(left?: NameWitness | null, right?: NameWitness | null) {
  return left?.name === right?.name && left?.source === right?.source
    && left?.sourceReference === right?.sourceReference;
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
      const entry: MatchEntry = matches.get(match.id) ?? { match, proofs: [] };
      let proof = entry.proofs.find((candidate) => candidate.match.sourceReference === match.sourceReference
        && sameWitness(candidate.match.targetWitness, match.targetWitness));
      if (!proof) {
        proof = { match, comparisons: [] };
        entry.proofs.push(proof);
      }
      let comparison = proof.comparisons.find((candidate) => candidate.match.matchKind === match.matchKind
        && sameWitness(candidate.match.ownerWitness, match.ownerWitness));
      if (!comparison) {
        comparison = { match, rows: [] };
        proof.comparisons.push(comparison);
      }
      comparison.rows.push(index + 1);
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
      {[...matches.values()].map(({ match, proofs }) => {
        const direct = proofs.length === 1 && !match.targetWitness;
        return <li key={match.id}>
          <p>
            <Link className="text-link" href={entityPath({ kind: "person", id: match.id })} prefetch={false}>{match.name}</Link>
            {" · "}{sourceLabel(match.source)}
            {direct && <SourceLink name={match.name} source={match.source} reference={match.sourceReference} />}
          </p>
          {proofs.map(({ match: proof, comparisons }, index) => {
            const reference = proof.targetWitness?.sourceReference ?? proof.sourceReference;
            return <div key={index}>
              {proof.targetWitness ? <p className="note">
                <WitnessCitation witness={proof.targetWitness} label="Graphie associée à la piste" />
              </p> : !direct && <p className="note">
                Graphie de la piste « {proof.name} » · {sourceLabel(proof.source)}
                <SourceLink name={proof.name} source={proof.source} reference={reference} />
              </p>}
              {comparisons.map(({ match: comparison, rows }, index) => <p className="note" key={index}>
                {grouped && `${rows.length === 1 ? "Avec la fiche" : "Avec les fiches"} ${rows.join(", ")} · `}{matchLabels[comparison.matchKind]}
                {comparison.ownerWitness && <><br />
                  <WitnessCitation witness={comparison.ownerWitness}
                    label={rows.length === 1 ? "Graphie associée à la fiche de départ" : "Graphie associée aux fiches de départ"}
                    sameReference={comparison.ownerWitness.sourceReference === reference} />
                </>}
              </p>)}
            </div>;
          })}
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
