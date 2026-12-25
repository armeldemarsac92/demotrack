import Link from "next/link";
import { ArrowUpRight, ChevronDown, FileText } from "lucide-react";
import { showDay, showPeriod, sourceNames, type Episode, type Proof } from "@/lib/core";

const states = { "en cours": "En cours", "à venir": "À venir", "terminée": "", "fin inconnue": "" };
const natures: Record<string, string> = {
  "fonction": "Fonction publique",
  "fonction gouvernementale": "Fonction publique",
  "mandat": "Mandat",
  "mandat électif": "Mandat déclaré",
  "activité professionnelle": "Activité déclarée",
  "conseil": "Activité déclarée",
  "direction": "Activité déclarée",
  "collaboration parlementaire": "Collaboration parlementaire",
};

const capital = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

export function Proofs({ proofs }: { proofs: Proof[] }) {
  return (
    <details className="evidence">
      <summary>
        <FileText size={17} aria-hidden="true" />
        {proofs.length === 1 ? "Voir la preuve" : `Voir les ${proofs.length} preuves`}
        <span className="evidence-sources">{[...new Set(proofs.map((proof) => sourceNames[proof.source] ?? proof.source))].join(" · ")}</span>
        <ChevronDown className="evidence-chevron" size={17} aria-hidden="true" />
      </summary>
      <ul className="evidence-body evidence-list">
        {proofs.map((proof) => (
          <li key={proof.id}>
            <h4>{sourceNames[proof.source] ?? proof.source}</h4>
            <blockquote>{proof.excerpt}</blockquote>
            <p className="note">Atteste : {proof.proves.join(", ")}. Vérifié le {showDay(proof.checkedOn)}.</p>
            <a className="text-link" href={proof.url} rel="noreferrer">Source officielle<ArrowUpRight size={15} aria-hidden="true" /></a>
          </li>
        ))}
      </ul>
    </details>
  );
}

// Une fonction dans une carrière : ce qui a été exercé, où, quand et d'après quoi.
export function CareerStep({ episode }: { episode: Episode }) {
  return (
    <li>
      <div className="position-tags">
        <span className="tag">{natures[episode.kind] ?? capital(episode.kind)}</span>
        {states[episode.state] && <span className="tag tag-current">{states[episode.state]}</span>}
      </div>
      <h3>{capital(episode.title)}</h3>
      {episode.organization && <p><Link className="text-link" href={`/organisations/${episode.organization.id}`} prefetch={false}>{episode.organization.name}</Link></p>}
      {episode.employer && <p>Auprès de <Link className="text-link" href={`/personnes/${episode.employer.id}`} prefetch={false}>{episode.employer.name}</Link></p>}
      <p className="episode-period">{showPeriod(episode)}</p>
      <Proofs proofs={episode.proofs} />
    </li>
  );
}

// Les listes longues : une ligne par fonction, la preuve en dessous. Sur la fiche d'un organisme, la personne passe devant.
export function EpisodeRows({ episodes, people = false }: { episodes: Episode[]; people?: boolean }) {
  return (
    <ul className="hierarchy">
      {episodes.map((episode) => (
        <li key={episode.id}>
          {people && <><Link className="text-link" href={`/personnes/${episode.person.id}`} prefetch={false}>{episode.person.name}</Link>, </>}
          <strong>{capital(episode.title)}</strong>
          {!people && episode.organization && <>, <Link className="text-link" href={`/organisations/${episode.organization.id}`} prefetch={false}>{episode.organization.name}</Link></>}
          <p className="note">{showPeriod(episode)}</p>
          <Proofs proofs={episode.proofs} />
        </li>
      ))}
    </ul>
  );
}
