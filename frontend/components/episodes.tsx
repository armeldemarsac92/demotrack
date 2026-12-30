import Link from "next/link";
import { ArrowUpRight, ChevronDown, FileText } from "lucide-react";
import { capital, explain, showDate, showDay, showPeriod, sourceNames, type Episode, type Proof } from "@/lib/core";

const states = { "en cours": "En cours", "à venir": "À venir", "terminée": "", "fin inconnue": "" };
const natures: Record<string, string> = {
  "fonction": "Fonction publique",
  "fonction gouvernementale": "Fonction publique",
  "mandat": "Mandat",
  "mandat électif": "Mandat déclaré",
  "suppléance": "Suppléance",
  "activité professionnelle": "Activité déclarée",
  "conseil": "Activité déclarée",
  "direction": "Activité déclarée",
  "représentation d'intérêts": "Lobbying déclaré",
  "collaboration parlementaire": "Collaboration parlementaire",
};

// Deux pièces d'une même source se distinguent par la date de leur édition.
const producer = (proof: Proof, among: Proof[] = []) => (sourceNames[proof.source] ?? proof.source)
  + (proof.editionOn && among.some((other) => other !== proof && other.source === proof.source) ? `, ${showDay(proof.editionOn)}` : "");

// Une fiche réunie ou séparée à la main le dit.
export function Overridden() {
  return <p className="explain">Une décision manuelle s’applique à cette fiche : un rapprochement y a été corrigé à la main.</p>;
}

export function OfficialLink({ proof }: { proof: Proof }) {
  return (
    <a className="text-link" href={proof.url} rel="noreferrer">
      {proof.exact ? "Page officielle" : "Fichier officiel"}<ArrowUpRight size={15} aria-hidden="true" />
    </a>
  );
}

// Sans le contexte visuel, « Voir la preuve » répété dix fois ne dit pas de quoi : le titre suit, pour les lecteurs d'écran.
function Of({ episode }: { episode: Episode }) {
  return <span className="visually-hidden"> : {capital(episode.title)}</span>;
}

function Proofs({ episode }: { episode: Episode }) {
  const { proofs } = episode;
  return (
    <details className="evidence">
      <summary>
        <FileText size={17} aria-hidden="true" />
        {proofs.length === 1 ? "Voir la preuve" : `Voir les ${proofs.length} preuves`}<Of episode={episode} />
        <span className="evidence-sources">{[...new Set(proofs.map((proof) => producer(proof)))].join(" · ")}</span>
        <ChevronDown className="evidence-chevron" size={17} aria-hidden="true" />
      </summary>
      <ul className="evidence-body evidence-list">
        {proofs.map((proof) => (
          <li key={proof.id}>
            <h4>{producer(proof, proofs)}</h4>
            <blockquote>{proof.excerpt}</blockquote>
            <p className="proof-links">
              <OfficialLink proof={proof} />
              <Link className="text-link" href={`/preuves/${proof.id}`} prefetch={false}>Détail de la pièce<Of episode={episode} /></Link>
            </p>
          </li>
        ))}
      </ul>
    </details>
  );
}

// Une fonction n'est que probable quand rien n'identifie la personne dans ses pièces. La raison du rapprochement est dite.
function Doubt({ episode }: { episode: Episode }) {
  const reasons = episode.proofs.find((proof) => proof.reasons)?.reasons;
  if (episode.level !== "probable") return null;
  return <p className="doubt"><strong>Probablement la même personne.</strong>{reasons && ` ${capital(explain(reasons))}.`}</p>;
}

// Un parcours publié et un acte officiel ne donnent pas la même date : l'acte l'emporte.
function Overruled({ episode }: { episode: Episode }) {
  return episode.overruled.map(({ side, act, signed, declared }) => (
    <p className="doubt" key={side}>
      <strong>{signed ? `L’acte du Journal officiel, signé ${showDate(act, "le ")}, ne va pas avec la date de ${side} déclarée.` : `Le Journal officiel donne une autre date de ${side} : ${showDate(act)}.`}</strong>
      {signed ? " Il ne donne pas de date d’effet, mais c’est lui qui fait foi." : " C’est elle qui fait foi."}
      {declared ? ` Un parcours publié déclare : ${showDate(declared)}.` : " Celle-ci n’est que déclarée dans un parcours publié."}
    </p>
  ));
}

// L'organisme cité par son seul nom : la fiche ouverte est sans doute la bonne, et la raison est dite.
export function OrganizationDoubt({ episode }: { episode: Episode }) {
  if (!episode.organizationReasons) return null;
  return <p className="note">Organisme probable : {explain(episode.organizationReasons)}.</p>;
}

// Le ministre ou l’élu servi, reconnu par sa seule signature.
export function EmployerDoubt({ episode }: { episode: Episode }) {
  if (!episode.employerReasons || !episode.employer) return null;
  return <p className="note">Rattachement probable de <strong>{episode.employer.name}</strong> : {explain(episode.employerReasons)}.</p>;
}

// Une fonction dans une carrière : ce qui a été exercé, où, quand et d'après quoi.
export function CareerStep({ episode }: { episode: Episode }) {
  return (
    <li id={`e-${episode.id}`}>
      <div className="position-tags">
        <span className="tag">{natures[episode.kind] ?? capital(episode.kind)}</span>
        {episode.level === "probable" && <span className="tag tag-doubt">Probable</span>}
        {episode.situations.map((situation) => <span className="tag" key={situation}>{capital(situation)}</span>)}
        {states[episode.state] && <span className="tag tag-current">{states[episode.state]}</span>}
      </div>
      <h3>{capital(episode.title)}</h3>
      {episode.organization && <p><Link className="text-link" href={`/organisations/${episode.organization.id}`} prefetch={false}>{episode.organization.name}</Link></p>}
      <OrganizationDoubt episode={episode} />
      {episode.employer && <p>Auprès de <Link className="text-link" href={`/personnes/${episode.employer.id}`} prefetch={false}>{episode.employer.name}</Link></p>}
      <EmployerDoubt episode={episode} />
      <p className="episode-period">{showPeriod(episode)}</p>
      <Overruled episode={episode} />
      <Doubt episode={episode} />
      <Proofs episode={episode} />
    </li>
  );
}

// Les listes longues : une ligne par fonction, un lien par pièce. Sur la fiche d'un organisme, la personne passe devant.
export function EpisodeRows({ episodes, people = false, anchors = false, note }: { episodes: Episode[]; people?: boolean; anchors?: boolean; note?: (episode: Episode) => string }) {
  return (
    <ul className="hierarchy">
      {episodes.map((episode) => (
        <li id={anchors ? `e-${episode.id}` : undefined} key={episode.id}>
          {people && <><Link className="text-link" href={`/personnes/${episode.person.id}`} prefetch={false}>{episode.person.name}</Link>, </>}
          <strong>{capital(episode.title)}</strong>
          {!people && episode.organization && <>, <Link className="text-link" href={`/organisations/${episode.organization.id}`} prefetch={false}>{episode.organization.name}</Link></>}
          {episode.employer && <>, auprès de <Link className="text-link" href={`/personnes/${episode.employer.id}`} prefetch={false}>{episode.employer.name}</Link></>}
          <p className="note">{[showPeriod(episode), ...episode.situations.map(capital)].filter(Boolean).join(" · ")}</p>
          {note && <p>{note(episode)}</p>}
          <OrganizationDoubt episode={episode} />
          <EmployerDoubt episode={episode} />
          <Overruled episode={episode} />
          <Doubt episode={episode} />
          <p className="proof-links">
            <FileText size={15} aria-hidden="true" />
            {episode.proofs.map((proof) => <Link className="text-link" href={`/preuves/${proof.id}`} prefetch={false} key={proof.id}><span className="visually-hidden">Pièce </span>{producer(proof, episode.proofs)}<Of episode={episode} /></Link>)}
          </p>
        </li>
      ))}
    </ul>
  );
}
